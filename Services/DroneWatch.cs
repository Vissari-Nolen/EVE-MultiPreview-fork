using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace EveMultiPreview.Services;

/// <summary>One "Drones stopped" alert: the character to name and the text (seconds since the last drone hit).</summary>
public sealed record DroneAlert(string Character, string Text);

/// <summary>
/// "Drones stopped" (<c>drones_stopped</c>), the proxy for "my drones are in trouble". EVE's combat log has no line for
/// damage done TO your own drones (a rat shooting your drones writes nothing in your log), so that can't be read. What the
/// log does show is every hit your drones land (the weapon part of an outgoing hit is the drone's name,
/// "... - Hobgoblin II - Hits"). This watch arms a character when its drones hit, and raises the event once when no drone
/// hit has been logged for the grace period while the character is still in combat: it is still being shot, or its own
/// guns or missiles are still hitting, after the drones went quiet. That is what dead drones, drones that lost their
/// target, or drones stuck on a far rat look like. A cleared room (nothing shoots, nothing is shot) raises nothing.
/// "Drones returning" (the recall line) and travel disarm the character. App asks it on its half-second timer.
/// </summary>
public sealed class DroneWatch
{
    public const string EventKey = "drones_stopped", Severity = "warning";
    public const int MinSeconds = 3, MaxSeconds = 120, DefaultSeconds = 10;

    /// <summary>Combat drone hull names. Faction, navy, augmented, integrated and mutated drones carry the base name
    /// ("Federation Navy Hobgoblin", "Integrated Hammerhead"), so the base names cover them.</summary>
    public static IReadOnlyList<string> BuiltInNames { get; } = new[]
    {
        // light
        "Acolyte", "Hobgoblin", "Hornet", "Warrior",
        // medium
        "Infiltrator", "Hammerhead", "Vespa", "Valkyrie",
        // heavy
        "Praetor", "Ogre", "Wasp", "Berserker",
        // sentry
        "Curator", "Garde", "Warden", "Bouncer",
        // other damage drones
        "Gecko",
    };

    /// <summary>Off until switched on: a missing key is off.</summary>
    public static bool IsOn(Models.AppSettings s) =>
        s.EnabledAlertTypes is { } types && types.TryGetValue(EventKey, out var on) && on;

    public static int Seconds(Models.AppSettings? s) =>
        Math.Clamp(s?.DronesStoppedSeconds ?? DefaultSeconds, MinSeconds, MaxSeconds);

    private static readonly Regex BuiltIn = Build(BuiltInNames);
    private static string _extraText = "";
    private static Regex? _extra;
    private static readonly object ExtraLock = new();

    private static Regex Build(IEnumerable<string> names)
    {
        var parts = new List<string>();
        foreach (var n in names)
        {
            var t = n.Trim();
            if (t.Length > 0) parts.Add(Regex.Escape(t));
        }
        if (parts.Count == 0) return new Regex("(?!)");
        return new Regex(@"(?<![\p{L}\p{N}])(?:" + string.Join("|", parts) + @")(?![\p{L}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    /// <summary>Whether the weapon part of an outgoing hit names a drone: a built-in drone name, or one of the player's
    /// own (<paramref name="extraNames"/>, comma or ';' separated), as a whole word.</summary>
    public static bool IsDrone(string? weapon, string? extraNames = null)
    {
        if (string.IsNullOrWhiteSpace(weapon)) return false;
        if (BuiltIn.IsMatch(weapon)) return true;
        if (string.IsNullOrWhiteSpace(extraNames)) return false;
        Regex extra;
        lock (ExtraLock)
        {
            if (_extra == null || !string.Equals(_extraText, extraNames, StringComparison.Ordinal))
            {
                _extra = Build(extraNames.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries));
                _extraText = extraNames;
            }
            extra = _extra;
        }
        return extra.IsMatch(weapon);
    }

    private sealed class State
    {
        public DateTime LastDrone;
        public DateTime LastFight;   // the last incoming hit or own non-drone hit
        public bool HasFight;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, State> _armed = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _enabled;

    /// <summary>While false, the log thread notes nothing; switching off clears armed characters.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (value) { _enabled = true; return; }
            if (!_enabled) return;
            lock (_lock)
            {
                _enabled = false;
                _armed.Clear();
            }
        }
    }

    /// <summary>The character's drones landed a hit: it is armed, and a fresh grace window starts.</summary>
    public void DroneHit(string character, DateTime utc)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(character)) return;
        lock (_lock)
        {
            if (!_enabled) return;
            if (!_armed.TryGetValue(character, out var s)) _armed[character] = s = new State();
            s.LastDrone = utc;
        }
    }

    /// <summary>The character is still fighting: it took a hit, or its own guns or missiles landed one. Only counts for a
    /// character whose drones were hitting.</summary>
    public void Fighting(string character, DateTime utc)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(character)) return;
        lock (_lock)
        {
            if (!_armed.TryGetValue(character, out var s)) return;
            s.LastFight = utc;
            s.HasFight = true;
        }
    }

    /// <summary>Disarms the character (drones recalled, a system jump, undock, fleet warp, regroup).</summary>
    public void Disarm(string character)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(character)) return;
        lock (_lock) _armed.Remove(character);
    }

    /// <summary>The armed characters whose drones have been quiet for at least <paramref name="graceSeconds"/> while the
    /// character kept fighting after the last drone hit, within the grace period, each once (it is disarmed until its
    /// drones hit again). A character not logged in is forgotten; a time ahead of now (clock set back) is taken as now.</summary>
    public IReadOnlyList<DroneAlert> Check(DateTime utcNow, IEnumerable<string> loggedIn, int graceSeconds)
    {
        lock (_lock)
        {
            if (_armed.Count == 0) return Array.Empty<DroneAlert>();
        }
        var present = new HashSet<string>(loggedIn, StringComparer.OrdinalIgnoreCase);
        var grace = TimeSpan.FromSeconds(Math.Clamp(graceSeconds, MinSeconds, MaxSeconds));
        List<DroneAlert>? told = null;
        lock (_lock)
        {
            foreach (var name in new List<string>(_armed.Keys))
            {
                if (!present.Contains(name)) { _armed.Remove(name); continue; }
                var s = _armed[name];
                if (s.LastDrone > utcNow) s.LastDrone = utcNow;
                if (s.LastFight > utcNow) s.LastFight = utcNow;
                var quiet = utcNow - s.LastDrone;
                if (quiet < grace) continue;
                bool fightingAfter = s.HasFight && s.LastFight > s.LastDrone && utcNow - s.LastFight <= grace;
                if (!fightingAfter)
                {
                    // Quiet for long with no fight since: the room is cleared (or the drones were pulled). Forget it.
                    if (quiet >= grace + grace) _armed.Remove(name);
                    continue;
                }
                _armed.Remove(name);
                (told ??= new List<DroneAlert>()).Add(new DroneAlert(name,
                    string.Format(CultureInfo.InvariantCulture, "no drone hits {0} s", (int)quiet.TotalSeconds)));
            }
        }
        return (IReadOnlyList<DroneAlert>?)told ?? Array.Empty<DroneAlert>();
    }
}
