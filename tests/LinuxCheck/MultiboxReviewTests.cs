using System.Text;
using EveMultiPreview.Services;

namespace EveMultiPreview.LinuxChecks;

/// <summary>Review checks for "Heavy shield damage" and "Drones stopped": abyssal-style fights read from real-format log
/// lines (the shapes of tests/EveMultiPreview.Tests/Fixtures/logs/en.json: combat.hit.out.npc, combat.hit.in.npc.weapon,
/// combat.miss.out, combat.miss.in.npc, notify.mine.depleted, notify.drones.back) through the real log monitor, wired to
/// the watches the way App.xaml.cs and Linux/Alerts.cs wire them, on a clock the test moves.</summary>
public sealed class MultiboxReviewTests
{
    private const string Ts = "[ 2026.01.01 00:00:00 ] ";
    private const string Pilot = "Fixture Listener";

    private static string Out(int amount, string target, string weapon, string quality = "Hits") =>
        Ts + $"(combat) <color=0xff00ffff><b>{amount}</b> <color=0x77ffffff><font size=10>to</font> <b><color=0xffffffff>{target}</b><font size=10><color=0x77ffffff> - {weapon} - {quality}";

    private static string In(int amount, string source, string weapon, string quality = "Hits") =>
        Ts + $"(combat) <color=0xffcc0000><b>{amount}</b> <color=0x77ffffff><font size=10>from</font> <b><color=0xffffffff>{source}</b><font size=10><color=0x77ffffff> - {weapon} - {quality}";

    private static string OutMiss(string drone, string npc) => Ts + $"(combat) Your {drone} misses {npc} completely - {drone}";
    private static string InMiss(string npc) => Ts + $"(combat) {npc} misses you completely";

    private const string Npc = "Angel Outer Zarzakh Dramiel";
    private static readonly string DroneHit = Out(52, Npc, "Hammerhead II");
    private static readonly string DroneMiss = OutMiss("Hammerhead II", Npc);
    private static readonly string GunMiss = OutMiss("125mm Gatling AutoCannon II", Npc);
    private static string RatHit(int amount) => In(amount, Npc, "Hobgoblin II", "Penetrates");
    private const string Depleted = Ts + "(notify) Miner II deactivates as it finds the resource it was harvesting a pale shadow of its former glory.";

    private sealed class Wired : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "emp-review-" + Guid.NewGuid().ToString("N"));
        private readonly string _file;
        public LogMonitorService Monitor { get; } = new();
        public DroneWatch Drones { get; } = new() { Enabled = true };
        public ShieldWatch Shield { get; } = new();
        public List<string> Alerts { get; } = new();
        public List<string> MissWeapons { get; } = new();
        public DateTime Now = new(2026, 12, 30, 1, 0, 0, DateTimeKind.Utc);

        public Wired(string shieldHp = Pilot + "=1000", Dictionary<string, bool>? on = null)
        {
            var game = Directory.CreateDirectory(Path.Combine(_dir, "Gamelogs")).FullName;
            _file = Path.Combine(game, "20260101_000000_9900000001.txt");
            File.WriteAllText(_file,
                "------------------------------------------------------------\r\n  Gamelog\r\n" +
                $"  Listener: {Pilot}\r\n  Session Started: 2026.01.01 00:00:00\r\n" +
                "------------------------------------------------------------\r\n", new UTF8Encoding(false));
            Monitor.SetCooldown(0);
            Monitor.PveMode = true;
            if (on != null) Monitor.SetEnabledAlertTypes(on);
            Shield.Configure(shieldHp, 30, 10);
            Shield.Enabled = true;
            Monitor.AlertTriggered += (who, type, severity) => Alerts.Add($"{type}:{severity}");
            // As App.xaml.cs wires them.
            Monitor.DamageReceived += d => { Shield.Hit(d.CharacterName, d.Amount, Now); Drones.Fighting(d.CharacterName, Now); };
            Monitor.DamageDealt += d =>
            {
                if (DroneWatch.IsDrone(d.Weapon)) Drones.DroneHit(d.CharacterName, Now);
                else Drones.Fighting(d.CharacterName, Now);
            };
            Monitor.OutgoingMissBy += (c, weapon) =>
            {
                MissWeapons.Add(weapon);
                if (DroneWatch.IsDrone(weapon)) Drones.DroneHit(c, Now);
                else Drones.Fighting(c, Now);
            };
            Monitor.DronesRecalled += c => Drones.Disarm(c);
            Monitor.TravelStarted += c => { Drones.Disarm(c); Shield.Forget(c); };
            Monitor.Reconfigure(null, game, chatEnabled: false, gameEnabled: true);
            Monitor.PollOnce();
        }

        public void Game(params string[] lines)
        {
            File.AppendAllText(_file, string.Concat(lines.Select(l => l + "\r\n")), new UTF8Encoding(false));
            Monitor.PollOnce();
        }

        public void Pass(double seconds) => Now = Now.AddSeconds(seconds);
        public IReadOnlyList<DroneAlert> Check(int grace = 10) => Drones.Check(Now, new[] { Pilot }, grace);
        public IReadOnlyList<ShieldAlert> Drain() => Shield.Drain(new[] { Pilot });

        public void Dispose()
        {
            Monitor.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }
    }

    // ── Drones stopped ──

    [Fact]
    public void OutgoingMiss_CarriesTheDroneOrWeaponName()
    {
        using var w = new Wired();
        w.Game(DroneMiss, GunMiss);
        Assert.Equal(new[] { "Hammerhead II", "125mm Gatling AutoCannon II" }, w.MissWeapons);
    }

    [Fact]
    public void DronesMissingASmallRat_WhileUnderFire_AreStillWorking_NoAlert()
    {
        // Abyssal frigates: medium drones miss a lot. Misses mean the drones are out and shooting.
        using var w = new Wired();
        w.Game(DroneHit);
        for (int s = 0; s < 30; s++) { w.Pass(1); w.Game(RatHit(20), DroneMiss); Assert.Empty(w.Check()); }
    }

    [Fact]
    public void DronesDie_ShipStillShot_IsToldOnceWithinTheGrace()
    {
        using var w = new Wired();
        for (int s = 0; s < 5; s++) { w.Game(DroneHit, RatHit(15)); w.Pass(1); }
        int toldAt = -1;
        for (int s = 0; s < 20 && toldAt < 0; s++)
        {
            w.Game(RatHit(15));
            if (w.Check().Count == 1) toldAt = s;
            w.Pass(1);
        }
        Assert.InRange(toldAt, 9, 11);
        for (int s = 0; s < 20; s++) { w.Game(RatHit(15)); w.Pass(1); Assert.Empty(w.Check()); }   // once per streak
    }

    [Fact]
    public void GunMisses_AfterTheDronesWentQuiet_CountAsStillFighting()
    {
        using var w = new Wired();
        w.Game(DroneHit);
        for (int s = 0; s < 11; s++) { w.Pass(1); w.Game(GunMiss); }
        Assert.Single(w.Check());
    }

    [Fact]
    public void DronesRearm_AfterTheyHitAgain()
    {
        using var w = new Wired();
        w.Game(DroneHit);
        for (int s = 0; s < 11; s++) { w.Pass(1); w.Game(RatHit(10)); }
        Assert.Single(w.Check());
        w.Game(DroneHit);                                     // relaunched
        for (int s = 0; s < 11; s++) { w.Pass(1); w.Game(RatHit(10)); }
        Assert.Single(w.Check());
    }

    [Fact]
    public void IncomingNpcMisses_RaiseNoDroneOrShieldAlert_InPveMode()
    {
        using var w = new Wired();
        w.Game(DroneHit);
        for (int s = 0; s < 15; s++) { w.Pass(1); w.Game(InMiss(Npc)); }
        Assert.Empty(w.Drain());
        Assert.Empty(w.Alerts);
    }

    // ── Heavy shield damage ──

    [Fact]
    public void Shield_ASecondStreak_StartingWithOneBigHit_IsToldAgain()
    {
        // 1000 HP, 30% in 10 s. First streak told; the window empties; the next fight opens with a 200 (>= half of 300).
        using var w = new Wired();
        w.Game(RatHit(350));
        Assert.Single(w.Drain());
        w.Pass(30);
        w.Game(RatHit(200));
        w.Pass(1);
        w.Game(RatHit(200));                                   // 400 in the window: a new streak
        Assert.Single(w.Drain());
    }

    [Fact]
    public void Shield_OneAlphaStrikeOverTheShare_AfterAnEarlierStreak_IsTold()
    {
        using var w = new Wired();
        w.Game(RatHit(400));
        Assert.Single(w.Drain());
        w.Pass(60);
        w.Game(RatHit(500));
        Assert.Single(w.Drain());
    }

    [Fact]
    public void Shield_AContinuousFightOverTheShare_IsToldOnce()
    {
        using var w = new Wired();
        for (int s = 0; s < 60; s++) { w.Game(RatHit(60)); w.Pass(1); }   // ~600 per 10 s, never below half
        Assert.Single(w.Drain());
    }

    [Fact]
    public void Shield_PerCharacterHp_OnlyTheNamedCharacterIsTold()
    {
        using var w = new Wired("Someone Else=1000");
        w.Game(RatHit(900));
        Assert.Empty(w.Drain());
    }

    [Fact]
    public void Shield_AJumpForgetsTheStreak()
    {
        using var w = new Wired();
        w.Game(RatHit(200));
        w.Shield.Forget(Pilot);
        w.Game(RatHit(200));
        Assert.Empty(w.Drain());
    }

    // ── Asteroid depleted: raised from the real line, info, blinking by default ──

    [Fact]
    public void AsteroidDepleted_RealLine_RaisesTheInfoEvent_ThatBlinksByDefault()
    {
        using var w = new Wired(on: new Dictionary<string, bool> { ["mine_asteroid_depleted"] = true });
        w.Game(Depleted);
        Assert.Contains("mine_asteroid_depleted:info", w.Alerts);
        Assert.False(EveMultiPreview.SettingsUi.AlertFields.Steady(new Models.AppSettings(), "mine_asteroid_depleted", "info"));
    }
}
