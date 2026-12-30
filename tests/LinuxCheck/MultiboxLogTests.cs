using System.Text;
using EveMultiPreview.Services;

namespace EveMultiPreview.LinuxChecks;

/// <summary>"Drones stopped" and "Heavy shield damage" read from real log lines: the real log monitor reads a game log in a
/// temp folder (PollOnce, its thread never started), as the Windows tests' GoldenLog does, and its events are wired to a
/// DroneWatch and a ShieldWatch the way App.xaml.cs and Linux/Alerts.cs wire them, on a test clock. The lines are the
/// shapes of tests/EveMultiPreview.Tests/Fixtures/logs/en.json (combat.hit.out.npc, combat.hit.out.player,
/// combat.hit.in.npc.weapon, combat.hit.in.npc, notify.drones.back).</summary>
public sealed class MultiboxLogTests
{
    private const string Ts = "[ 2026.01.01 00:00:00 ] ";
    private const string Pilot = "Fixture Listener";

    private static string Out(int amount, string target, string? weapon, string quality = "Hits") =>
        Ts + $"(combat) <color=0xff00ffff><b>{amount}</b> <color=0x77ffffff><font size=10>to</font> <b><color=0xffffffff>{target}</b><font size=10><color=0x77ffffff> - "
           + (weapon == null ? quality : weapon + " - " + quality);

    private static string In(int amount, string source, string? weapon, string quality = "Hits") =>
        Ts + $"(combat) <color=0xffcc0000><b>{amount}</b> <color=0x77ffffff><font size=10>from</font> <b><color=0xffffffff>{source}</b><font size=10><color=0x77ffffff> - "
           + (weapon == null ? quality : weapon + " - " + quality);

    private static readonly string DroneHit = Out(52, "NPC", "Hobgoblin II");
    private static readonly string GunHit = Out(123, "Arch Gistum Centurion", "125mm Gatling AutoCannon II", "Smashes");
    private static readonly string NpcHitIn = In(123, "Angel Outer Zarzakh Dramiel", "Hobgoblin II", "Penetrates");
    private static readonly string BareNpcHitIn = In(12, "Guristas Despoiler", null, "Penetrates");
    private const string Recall = Ts + "(notify) All drones returning to drone bay";

    /// <summary>A game log in a temp folder, read by the real monitor one append at a time.</summary>
    private sealed class Log : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "emp-multibox-" + Guid.NewGuid().ToString("N"));
        private readonly string _file;
        public LogMonitorService Monitor { get; } = new();
        public List<DamageEvent> Dealt { get; } = new();
        public List<DamageEvent> Received { get; } = new();
        public List<string> Recalled { get; } = new();
        public List<string> Alerts { get; } = new();

        public Log(Dictionary<string, bool>? on = null, bool pveMode = true)
        {
            var game = Directory.CreateDirectory(Path.Combine(_dir, "Gamelogs")).FullName;
            _file = Path.Combine(game, "20260101_000000_9900000001.txt");
            File.WriteAllText(_file,
                "------------------------------------------------------------\r\n" +
                "  Gamelog\r\n" +
                $"  Listener: {Pilot}\r\n" +
                "  Session Started: 2026.01.01 00:00:00\r\n" +
                "------------------------------------------------------------\r\n", new UTF8Encoding(false));
            Monitor.SetCooldown(0);
            Monitor.PveMode = pveMode;
            if (on != null) Monitor.SetEnabledAlertTypes(on);
            Monitor.DamageDealt += Dealt.Add;
            Monitor.DamageReceived += Received.Add;
            Monitor.DronesRecalled += Recalled.Add;
            Monitor.AlertTriggered += (who, type, severity) => Alerts.Add($"{who}:{type}:{severity}");
            Monitor.Reconfigure(null, game, chatEnabled: false, gameEnabled: true);
            Monitor.PollOnce();
        }

        public void Game(params string[] lines)
        {
            File.AppendAllText(_file, string.Concat(lines.Select(l => l + "\r\n")), new UTF8Encoding(false));
            Monitor.PollOnce();
        }

        public void Dispose()
        {
            Monitor.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }
    }

    // ── (1) outgoing hits carry the weapon ──

    [Fact]
    public void OutgoingDroneHit_RaisesDamageDealt_WithTheDroneAsWeapon()
    {
        using var log = new Log();
        log.Game(DroneHit);
        var d = Assert.Single(log.Dealt);
        Assert.Equal(Pilot, d.CharacterName);
        Assert.Equal(52, d.Amount);
        Assert.Equal("NPC", d.SourceName);
        Assert.Equal("Hobgoblin II", d.Weapon);
        Assert.True(DroneWatch.IsDrone(d.Weapon));
        Assert.Empty(log.Received);
    }

    [Theory]
    [InlineData("Arch Gistum Centurion", "125mm Gatling AutoCannon II", "Smashes")]
    [InlineData("Sansha's Minion", "Scourge Fury Heavy Missile", "Hits")]
    [InlineData("G0lden[GLD.N](Sabre)", "125mm Gatling AutoCannon II", "Hits")]
    [InlineData("Fixture Alpha[-F-X-](Guardian)", "Heavy Pulse Laser II", "Smashes")]
    public void OutgoingGunOrMissileHit_HasANonDroneWeapon(string target, string weapon, string quality)
    {
        using var log = new Log();
        log.Game(Out(123, target, weapon, quality));
        var d = Assert.Single(log.Dealt);
        Assert.Equal(weapon, d.Weapon);
        Assert.False(DroneWatch.IsDrone(d.Weapon));
    }

    [Fact]
    public void OutgoingDroneHit_OnAPlayerFlyingADroneNamedShip_IsReadFromTheWeaponPart()
    {
        // The target's name or ship never makes the hit a drone hit: only the part behind the target is read.
        using var log = new Log();
        log.Game(Out(40, "Hobgoblin Pilot[HOB](Vexor)", "Heavy Pulse Laser II"), Out(40, "Some Pilot[X](Rifter)", "Federation Navy Hammerhead", "Penetrates"));
        Assert.Equal(new[] { "Heavy Pulse Laser II", "Federation Navy Hammerhead" }, log.Dealt.Select(d => d.Weapon));
        Assert.Equal(new[] { false, true }, log.Dealt.Select(d => DroneWatch.IsDrone(d.Weapon)));
    }

    // ── (2) incoming hits carry the weapon ──

    [Fact]
    public void IncomingHit_RaisesDamageReceived_WithTheWeapon()
    {
        using var log = new Log();
        log.Game(NpcHitIn, In(12, "Guristas Despoiler", "Scourge Fury Heavy Missile"));
        Assert.Equal(new[] { "Hobgoblin II", "Scourge Fury Heavy Missile" }, log.Received.Select(d => d.Weapon));
        Assert.All(log.Received, d => Assert.Equal(Pilot, d.CharacterName));
        Assert.Equal(new[] { 123, 12 }, log.Received.Select(d => d.Amount));
        Assert.Empty(log.Dealt);
    }

    // ── (3) the recall line ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DronesRecalled_FiresForTheRecallLine_WhetherDronesReturningIsOnOrNot(bool alertOn)
    {
        using var log = new Log(new() { [LogMonitorService.DronesReturning] = alertOn });
        log.Game(Recall);
        Assert.Equal(new[] { Pilot }, log.Recalled);
        Assert.Equal(alertOn ? new[] { $"{Pilot}:{LogMonitorService.DronesReturning}:info" } : Array.Empty<string>(), log.Alerts);
    }

    [Fact]
    public void DronesRecalled_FiresWithNoEventSwitchedOn_AndNotForOtherTagsOrWording()
    {
        using var log = new Log();
        log.Game(Recall.Replace("(notify)", "(combat)"), Recall.Replace("(notify)", "(None)"), Recall.Replace("to drone bay", ""));
        Assert.Empty(log.Recalled);
        log.Game(Recall);
        Assert.Equal(new[] { Pilot }, log.Recalled);
    }

    // ── (4) end to end ──

    /// <summary>The monitor wired to the two watches as App.xaml.cs does it, on a clock the test moves.</summary>
    private sealed class Wired : IDisposable
    {
        public Log Log { get; }
        public DroneWatch Drones { get; } = new() { Enabled = true };
        public ShieldWatch Shield { get; } = new();
        public DateTime Now = new(2026, 12, 30, 1, 0, 0, DateTimeKind.Utc);
        public List<bool> ShieldRaised { get; } = new();

        public Wired(string? extraDroneNames = null)
        {
            Log = new Log();
            Shield.Configure($"{Pilot}=1000", 30, 10);
            Shield.Enabled = true;
            Log.Monitor.DamageReceived += d =>
            {
                ShieldRaised.Add(Shield.Hit(d.CharacterName, d.Amount, Now));
                Drones.Fighting(d.CharacterName, Now);
            };
            Log.Monitor.DamageDealt += d =>
            {
                if (!Drones.Enabled) return;
                if (DroneWatch.IsDrone(d.Weapon, extraDroneNames)) Drones.DroneHit(d.CharacterName, Now);
                else Drones.Fighting(d.CharacterName, Now);
            };
            Log.Monitor.DronesRecalled += c => Drones.Disarm(c);
            Log.Monitor.TravelStarted += c => { Drones.Disarm(c); Shield.Forget(c); };
        }

        public void Pass(double seconds) => Now = Now.AddSeconds(seconds);
        public IReadOnlyList<DroneAlert> Check(int grace = 10) => Drones.Check(Now, new[] { Pilot }, grace);
        public void Dispose() => Log.Dispose();
    }

    [Fact]
    public void DroneHits_ThenIncomingFire_ThenQuiet_RaisesDronesStoppedOnce()
    {
        using var w = new Wired();
        for (int s = 0; s < 3; s++) { w.Log.Game(DroneHit); w.Pass(1); }
        Assert.Empty(w.Check());
        // Drones go quiet; the rats keep shooting.
        for (int s = 0; s < 8; s++) { w.Log.Game(NpcHitIn); Assert.Empty(w.Check()); w.Pass(1); }
        w.Pass(1);
        var told = Assert.Single(w.Check());
        Assert.Equal(Pilot, told.Character);
        Assert.StartsWith("no drone hits ", told.Text);
        // Told once: disarmed until the drones hit again.
        w.Log.Game(NpcHitIn);
        w.Pass(20);
        Assert.Empty(w.Check());
    }

    [Fact]
    public void DroneHits_ThenOwnGunsKeepHitting_RaisesDronesStopped()
    {
        using var w = new Wired();
        w.Log.Game(DroneHit);
        for (int s = 0; s < 11; s++) { w.Pass(1); w.Log.Game(GunHit); }
        Assert.Single(w.Check());
    }

    [Fact]
    public void DronesStillHitting_WhileUnderFire_RaisesNothing()
    {
        using var w = new Wired();
        for (int s = 0; s < 30; s++) { w.Log.Game(DroneHit, BareNpcHitIn); w.Pass(1); Assert.Empty(w.Check()); }
    }

    [Fact]
    public void ClearedRoom_NoFightAfterTheLastDroneHit_RaisesNothing()
    {
        using var w = new Wired();
        w.Log.Game(NpcHitIn, DroneHit);
        for (int s = 0; s < 40; s++) { w.Pass(1); Assert.Empty(w.Check()); }
    }

    [Fact]
    public void RecallLine_DisarmsTheCharacter()
    {
        using var w = new Wired();
        w.Log.Game(DroneHit);
        w.Pass(1);
        w.Log.Game(Recall);
        for (int s = 0; s < 15; s++) { w.Log.Game(NpcHitIn); w.Pass(1); }
        Assert.Empty(w.Check());
    }

    [Fact]
    public void IncomingFire_WithoutAnyDroneHit_NeverArms()
    {
        using var w = new Wired();
        w.Log.Game(GunHit);
        for (int s = 0; s < 15; s++) { w.Log.Game(NpcHitIn); w.Pass(1); }
        Assert.Empty(w.Check());
    }

    [Fact]
    public void ExtraDroneNames_ArmFromAnOwnName()
    {
        using var w = new Wired("Shiny Bug");
        w.Log.Game(Out(30, "NPC", "Shiny Bug I"));
        for (int s = 0; s < 11; s++) { w.Pass(1); w.Log.Game(BareNpcHitIn); }
        Assert.Single(w.Check());
    }

    [Fact]
    public void IncomingAmounts_RaiseHeavyShieldDamage_AtThirtyPercentOfShieldHp()
    {
        using var w = new Wired();
        // 123 + 123 = 246 < 300; the third makes 369 >= 30% of 1000.
        w.Log.Game(NpcHitIn);
        w.Pass(1);
        w.Log.Game(NpcHitIn);
        w.Pass(1);
        w.Log.Game(NpcHitIn);
        Assert.Equal(new[] { false, false, true }, w.ShieldRaised);
        var told = Assert.Single(w.Shield.Drain(new[] { Pilot }));
        Assert.Equal(Pilot, told.Character);
        Assert.Contains("36% shield", told.Text);
    }

    [Fact]
    public void IncomingAmounts_SpreadBeyondTheWindow_RaiseNoShieldAlert_AndOutgoingDamageNeverCounts()
    {
        using var w = new Wired();
        for (int i = 0; i < 6; i++) { w.Log.Game(NpcHitIn, Out(9999, "NPC", "Hobgoblin II")); w.Pass(5); }   // ~2 hits per 10 s window
        Assert.DoesNotContain(true, w.ShieldRaised);
        Assert.Empty(w.Shield.Drain(new[] { Pilot }));
    }
}
