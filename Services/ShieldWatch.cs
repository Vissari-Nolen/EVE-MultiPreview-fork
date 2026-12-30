using System;
using System.Collections.Generic;
using System.Globalization;

namespace EveMultiPreview.Services;

/// <summary>One "Heavy shield damage" alert: the character to name and the text (damage, window, share of shield).</summary>
public sealed record ShieldAlert(string Character, string Text);

/// <summary>
/// "Heavy shield damage" (<c>shield_damage</c>): raised when the damage a character takes within a rolling window reaches a
/// set share of that character's maximum shield HP. EVE's combat log gives the damage of every incoming hit (NPC hits
/// included) but never the ship's shield, so the maximum shield HP is typed in per character
/// (<see cref="Models.AppSettings.ShieldHpPerCharacter"/>); a character without a number is never told. The log thread
/// feeds it hits (<see cref="Hit"/>), which decide at once; App drains what was decided on its half-second timer
/// (<see cref="Drain"/>) and raises it through the same dispatcher as the other derived events, so the border flash,
/// the sound and the event's colour come from the event's own row in the table.
/// The event is told once per streak: it is told again only after the damage in the window has fallen below half the
/// threshold, so a long fight does not repeat it every hit (the dispatcher's quiet time also applies).
/// </summary>
public sealed class ShieldWatch
{
    public const string EventKey = "shield_damage", Severity = "critical";
    public const int MinPercent = 1, MaxPercent = 500, DefaultPercent = 30;
    public const int MinSeconds = 1, MaxSeconds = 120, DefaultSeconds = 10;

    /// <summary>The most hits kept per character; a heavier fight loses its oldest hits.</summary>
    public const int MaxHits = 4096;

    /// <summary>Off until switched on: a missing key is off.</summary>
    public static bool IsOn(Models.AppSettings s) =>
        s.EnabledAlertTypes is { } types && types.TryGetValue(EventKey, out var on) && on;

    public static int Percent(Models.AppSettings? s) => Math.Clamp(s?.ShieldDamagePercent ?? DefaultPercent, MinPercent, MaxPercent);
    public static int Seconds(Models.AppSettings? s) => Math.Clamp(s?.ShieldDamageSeconds ?? DefaultSeconds, MinSeconds, MaxSeconds);

    /// <summary>Reads "Name=HP" pairs, one per line or separated by ';'. The HP may hold thousands separators (',' '.' or
    /// a space) and may end in "hp". A pair that can't be read, or an HP of 0, is left out. Names are matched without
    /// regard to case; a name given twice keeps the last number.</summary>
    public static Dictionary<string, int> ParseHp(string? text)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return map;
        foreach (var raw in text.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = raw.LastIndexOf('=');
            if (eq < 0) eq = raw.LastIndexOf(':');
            if (eq <= 0) continue;
            var name = raw[..eq].Trim();
            var number = raw[(eq + 1)..].Trim();
            if (number.EndsWith("hp", StringComparison.OrdinalIgnoreCase)) number = number[..^2].Trim();
            var digits = new System.Text.StringBuilder();
            foreach (char c in number)
            {
                if (char.IsDigit(c)) digits.Append(c);
                else if (c is ',' or '.' or ' ' or '\u00a0' or '\'') continue;
                else { digits.Clear(); break; }
            }
            if (name.Length == 0 || digits.Length == 0 || digits.Length > 9) continue;
            int hp = int.Parse(digits.ToString(), CultureInfo.InvariantCulture);
            if (hp <= 0) continue;
            map[name] = hp;
        }
        return map;
    }

    private sealed class State
    {
        public readonly Queue<(long At, int Amount)> Hits = new();
        public long Sum;
        public long LastAt;
        public bool Told;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, State> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ShieldAlert> _pending = new();
    private Dictionary<string, int> _hp = new(StringComparer.OrdinalIgnoreCase);
    private string _hpText = "";
    private int _percent = DefaultPercent, _seconds = DefaultSeconds;
    private volatile bool _enabled;

    /// <summary>While false, the log thread notes nothing; switching off forgets every character.</summary>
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
                _states.Clear();
                _pending.Clear();
            }
        }
    }

    /// <summary>The numbers in use: the shield HP text (parsed again only when it changed), the percent and the window,
    /// each held to its range. App calls it on its timer, before <see cref="Drain"/>.</summary>
    public void Configure(string? hpText, int percent, int seconds)
    {
        hpText ??= "";
        lock (_lock)
        {
            if (!string.Equals(hpText, _hpText, StringComparison.Ordinal))
            {
                _hp = ParseHp(hpText);
                _hpText = hpText;
            }
            _percent = Math.Clamp(percent, MinPercent, MaxPercent);
            _seconds = Math.Clamp(seconds, MinSeconds, MaxSeconds);
        }
    }

    /// <summary>The maximum shield HP in use for a character, or 0 when none was typed.</summary>
    public int HpOf(string character)
    {
        lock (_lock) return _hp.TryGetValue(character, out var hp) ? hp : 0;
    }

    /// <summary>One incoming hit of <paramref name="amount"/> on <paramref name="character"/> at <paramref name="utc"/>.
    /// Answers whether this hit raised the event (it is then queued for <see cref="Drain"/>).</summary>
    public bool Hit(string character, int amount, DateTime utc)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(character) || amount <= 0) return false;
        lock (_lock)
        {
            if (!_enabled || !_hp.TryGetValue(character, out var hp) || hp <= 0) return false;
            if (!_states.TryGetValue(character, out var s))
            {
                s = new State();
                _states[character] = s;
            }
            long now = utc.Ticks;
            long window = _seconds * TimeSpan.TicksPerSecond;
            var hits = s.Hits;
            if (hits.Count > 0 && now < s.LastAt) { hits.Clear(); s.Sum = 0; s.Told = false; }   // the clock went back
            while (hits.Count > 0 && hits.Peek().At <= now - window) s.Sum -= hits.Dequeue().Amount;
            long threshold = (long)hp * _percent;              // Sum * 100 >= hp * percent
            // Re-armed when the window, before this hit, fell below half the threshold: a fresh streak whose first hit is
            // big (an alpha strike, a small shield) is told too.
            if (s.Told && s.Sum * 200 < threshold) s.Told = false;
            hits.Enqueue((now, amount));
            s.Sum += amount;
            if (hits.Count > MaxHits) s.Sum -= hits.Dequeue().Amount;
            s.LastAt = now;

            if (s.Told || s.Sum * 100 < threshold) return false;
            s.Told = true;
            int share = (int)Math.Min(int.MaxValue, s.Sum * 100 / hp);
            _pending.Add(new ShieldAlert(character, string.Format(CultureInfo.InvariantCulture,
                "{0:N0} dmg in {1} s ({2}% shield)", s.Sum, _seconds, share)));
            return true;
        }
    }

    /// <summary>Disarms the character's streak (a jump, undock or fleet warp): damage before it does not count after.</summary>
    public void Forget(string character)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(character)) return;
        lock (_lock) _states.Remove(character);
    }

    /// <summary>The alerts decided since the last call, oldest first, for characters still logged in.</summary>
    public IReadOnlyList<ShieldAlert> Drain(IEnumerable<string> loggedIn)
    {
        lock (_lock)
        {
            if (_pending.Count == 0) return Array.Empty<ShieldAlert>();
        }
        var present = new HashSet<string>(loggedIn, StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            var told = new List<ShieldAlert>(_pending.Count);
            foreach (var a in _pending) if (present.Contains(a.Character)) told.Add(a);
            _pending.Clear();
            foreach (var name in new List<string>(_states.Keys)) if (!present.Contains(name)) _states.Remove(name);
            return told;
        }
    }
}
