using EveMultiPreview.Linux;
using EveMultiPreview.Models;
using EveMultiPreview.Services;
using EveMultiPreview.SettingsUi;

namespace EveMultiPreview.LinuxChecks;

/// <summary>"Heavy shield damage", "Drones stopped", the drone hit read from a real outgoing line, and info events that
/// may blink (asteroid depleted blinks by default).</summary>
public sealed class MultiboxAlertTests
{
    private static readonly DateTime T0 = new(2026, 12, 30, 1, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Main = { "Main" };

    // ── ShieldWatch ──

    [Fact]
    public void ParseHp_ReadsPairs_WithSeparators_AndSkipsJunk()
    {
        var map = ShieldWatch.ParseHp("Main=4,500; Alt Two = 12 000hp\nBad=abc;=5;NoNumber=;Zero=0;Colon Name: 800");
        Assert.Equal(4500, map["main"]);
        Assert.Equal(12000, map["Alt Two"]);
        Assert.Equal(800, map["Colon Name"]);
        Assert.False(map.ContainsKey("Bad"));
        Assert.False(map.ContainsKey("Zero"));
        Assert.False(map.ContainsKey("NoNumber"));
        Assert.Empty(ShieldWatch.ParseHp(null));
    }

    private static ShieldWatch Shield(string hp = "Main=1000", int percent = 30, int seconds = 10)
    {
        var w = new ShieldWatch();
        w.Configure(hp, percent, seconds);
        w.Enabled = true;
        return w;
    }

    [Fact]
    public void Shield_RaisesWhenWindowDamageReachesShare_OncePerStreak()
    {
        var w = Shield();
        Assert.False(w.Hit("Main", 100, T0));
        Assert.False(w.Hit("Main", 150, T0.AddSeconds(2)));
        Assert.True(w.Hit("Main", 60, T0.AddSeconds(4)));    // 310 >= 30% of 1000
        Assert.False(w.Hit("Main", 200, T0.AddSeconds(5)));  // same streak: told once
        var told = w.Drain(Main);
        Assert.Single(told);
        Assert.Equal("Main", told[0].Character);
        Assert.Contains("31% shield", told[0].Text);
        Assert.Empty(w.Drain(Main));
    }

    [Fact]
    public void Shield_OldHitsLeaveTheWindow_AndStreakRearmsBelowHalf()
    {
        var w = Shield();
        Assert.False(w.Hit("Main", 200, T0));
        Assert.False(w.Hit("Main", 200, T0.AddSeconds(11)));   // the first left the 10 s window
        Assert.True(w.Hit("Main", 100, T0.AddSeconds(12)));     // 300
        Assert.False(w.Hit("Main", 10, T0.AddSeconds(30)));     // window now 10 (< 150): armed again
        Assert.True(w.Hit("Main", 300, T0.AddSeconds(31)));     // 310
        Assert.Equal(2, w.Drain(Main).Count);
    }

    [Fact]
    public void Shield_CharacterWithoutHp_OrSwitchedOff_IsNeverTold()
    {
        var w = Shield("Other=1000");
        Assert.False(w.Hit("Main", 100000, T0));
        w.Enabled = false;
        Assert.False(w.Hit("Other", 100000, T0));
        Assert.Empty(w.Drain(new[] { "Main", "Other" }));
    }

    [Fact]
    public void Shield_ForgetEndsTheStreak_AndLoggedOutCharactersAreDropped()
    {
        var w = Shield();
        w.Hit("Main", 200, T0);
        w.Forget("Main");                                  // a jump: damage before it does not count after
        Assert.False(w.Hit("Main", 200, T0.AddSeconds(1)));
        Assert.True(w.Hit("Main", 200, T0.AddSeconds(2)));
        Assert.Empty(w.Drain(new[] { "Someone else" }));   // not logged in: not told
    }

    [Fact]
    public void Shield_NumbersAreHeldToTheirRanges()
    {
        var s = new AppSettings { ShieldDamagePercent = 0, ShieldDamageSeconds = 9999 };
        Assert.Equal(ShieldWatch.MinPercent, ShieldWatch.Percent(s));
        Assert.Equal(ShieldWatch.MaxSeconds, ShieldWatch.Seconds(s));
        Assert.Equal(ShieldWatch.DefaultPercent, ShieldWatch.Percent(new AppSettings()));
    }

    // ── DroneWatch ──

    [Theory]
    [InlineData("Hobgoblin II", true)]
    [InlineData("Federation Navy Hammerhead", true)]
    [InlineData("Integrated Acolyte", true)]
    [InlineData("Garde II", true)]
    [InlineData("'Augmented' Ogre", true)]
    [InlineData("125mm Gatling AutoCannon II", false)]
    [InlineData("Scourge Heavy Missile", false)]
    [InlineData("Mining Drone II", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsDrone_KnowsCombatDrones(string? weapon, bool expected) =>
        Assert.Equal(expected, DroneWatch.IsDrone(weapon));

    [Fact]
    public void IsDrone_TakesTheExtraNames()
    {
        Assert.False(DroneWatch.IsDrone("Shiny Bug I"));
        Assert.True(DroneWatch.IsDrone("Shiny Bug I", "Foo, Shiny Bug"));
    }

    [Fact]
    public void WeaponOfARealOutgoingDroneHit_IsTheDroneName()
    {
        const string line = "[ 2026.01.01 00:00:00 ] (combat) <color=0xff00ffff><b>52</b> <color=0x77ffffff><font size=10>to</font> <b><color=0xffffffff>Lucid Watchman</b><font size=10><color=0x77ffffff> - Hobgoblin II - Hits";
        int after = line.IndexOf("</b>", StringComparison.Ordinal) + 4;
        var weapon = LogMonitorService.ExtractWeaponText(line, after);
        Assert.Equal("Hobgoblin II", weapon);
        Assert.True(DroneWatch.IsDrone(weapon));
    }

    private static DroneWatch Drones()
    {
        var w = new DroneWatch { Enabled = true };
        return w;
    }

    [Fact]
    public void Drones_QuietWhileStillUnderFire_IsToldOnce()
    {
        var w = Drones();
        w.DroneHit("Main", T0);
        w.Fighting("Main", T0.AddSeconds(5));     // still shot after the last drone hit
        Assert.Empty(w.Check(T0.AddSeconds(9), Main, 10));
        w.Fighting("Main", T0.AddSeconds(10));
        var told = w.Check(T0.AddSeconds(11), Main, 10);
        Assert.Single(told);
        Assert.Contains("11 s", told[0].Text);
        Assert.Empty(w.Check(T0.AddSeconds(12), Main, 10));   // disarmed until the drones hit again
    }

    [Fact]
    public void Drones_ClearedRoom_RaisesNothing()
    {
        var w = Drones();
        w.Fighting("Main", T0);                   // before the drones hit: does not count
        w.DroneHit("Main", T0.AddSeconds(1));
        Assert.Empty(w.Check(T0.AddSeconds(30), Main, 10));
        Assert.Empty(w.Check(T0.AddSeconds(60), Main, 10));
    }

    [Fact]
    public void Drones_OldFightOutsideTheGrace_RaisesNothing()
    {
        var w = Drones();
        w.DroneHit("Main", T0);
        w.Fighting("Main", T0.AddSeconds(2));
        Assert.Empty(w.Check(T0.AddSeconds(30), Main, 10));   // last fight 28 s ago: it ended
    }

    [Fact]
    public void Drones_RecallOrTravelDisarms_AndUnarmedFightingIsIgnored()
    {
        var w = Drones();
        w.Fighting("Main", T0);                   // never had drones out
        Assert.Empty(w.Check(T0.AddSeconds(30), Main, 10));
        w.DroneHit("Main", T0.AddSeconds(31));
        w.Disarm("Main");
        w.Fighting("Main", T0.AddSeconds(40));
        Assert.Empty(w.Check(T0.AddSeconds(45), Main, 10));
    }

    [Fact]
    public void Drones_SwitchedOffNotesNothing()
    {
        var w = new DroneWatch();
        w.DroneHit("Main", T0);
        w.Fighting("Main", T0.AddSeconds(5));
        w.Enabled = true;
        Assert.Empty(w.Check(T0.AddSeconds(11), Main, 10));
    }

    // ── Events, switches, settings cards ──

    [Fact]
    public void NewEvents_AreListed_OffUntilSwitchedOn_AndInTheLiveStateKeys()
    {
        var s = new AppSettings();
        foreach (var key in new[] { ShieldWatch.EventKey, DroneWatch.EventKey })
        {
            Assert.Contains(AlertEvents.Listed, e => e.Key == key);
            Assert.Contains(key, LiveState.EventKeys);
            Assert.False(AlertFields.IsOn(s, key));
            AlertFields.SetOn(s, key, true);
            Assert.True(AlertFields.IsOn(s, key));
        }
        Assert.True(ShieldWatch.IsOn(s));
        Assert.True(DroneWatch.IsOn(s));
    }

    [Fact]
    public void NewCards_AreSupportedOnLinux()
    {
        foreach (var id in new[] { "alerts.events.shieldPercent", "alerts.events.shieldSeconds", "alerts.events.shieldHp",
                                   "alerts.events.dronesStoppedSeconds", "alerts.events.extraDroneNames" })
            Assert.Equal(LinuxSupport.Support.Supported, LinuxSupport.Items[id]);
    }

    [Fact]
    public void InfoEvents_SteadyByDefault_ExceptAsteroidDepleted_AndAStoredChoiceWins()
    {
        var s = new AppSettings();
        Assert.True(AlertFields.Steady(s, "system_change", AlertEvents.Info));
        Assert.False(AlertFields.Steady(s, "mine_asteroid_depleted", AlertEvents.Info));
        Assert.False(AlertFields.Steady(s, "attack", AlertEvents.Critical));
        s.AlertSolidBorder["system_change"] = false;
        Assert.False(AlertFields.Steady(s, "system_change", AlertEvents.Info));
        s.AlertSolidBorder["mine_asteroid_depleted"] = true;
        Assert.True(AlertFields.Steady(s, "mine_asteroid_depleted", AlertEvents.Info));
        s.AlertSolidBorder["attack"] = true;
        Assert.True(AlertFields.Steady(s, AlertEvents.Find("attack")));
    }

    // ── The five new keys are saved with the settings file ──

    [Fact]
    public void NewKeys_AreSavedNextToStoppedShooting_AndReadBack()
    {
        var canonical = SettingsService.Canonical(new AppSettings());
        int shooting = canonical.IndexOf("\"StoppedShootingSeconds\": 15,", StringComparison.Ordinal);
        Assert.True(shooting > 0);
        var order = new[] { "\"ShieldDamagePercent\": 30,", "\"ShieldDamageSeconds\": 10,", "\"ShieldHpPerCharacter\": \"\",",
                            "\"DronesStoppedSeconds\": 10,", "\"ExtraDroneNames\": \"\"," };
        int at = shooting;
        foreach (var line in order)
        {
            int next = canonical.IndexOf(line, StringComparison.Ordinal);
            Assert.True(next > at, line + " is saved, in order, after StoppedShootingSeconds");
            at = next;
        }

        var dir = Path.Combine(Path.GetTempPath(), "evemp-multibox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var first = new SettingsService(path);
            first.Load();
            first.Settings.ShieldDamagePercent = 45;
            first.Settings.ShieldDamageSeconds = 7;
            first.Settings.ShieldHpPerCharacter = "Main=4500; Alt Two=12000";
            first.Settings.DronesStoppedSeconds = 20;
            first.Settings.ExtraDroneNames = "Custom Drone I";
            first.Save();
            var second = new SettingsService(path);
            second.Load();
            var r = second.Settings;
            Assert.Equal((45, 7, "Main=4500; Alt Two=12000", 20, "Custom Drone I"),
                (r.ShieldDamagePercent, r.ShieldDamageSeconds, r.ShieldHpPerCharacter, r.DronesStoppedSeconds, r.ExtraDroneNames));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
