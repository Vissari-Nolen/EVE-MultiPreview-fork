using System;
using System.Linq;
using EveMultiPreview.Models;
using EveMultiPreview.Services;
using EveMultiPreview.SettingsUi;
using EveMultiPreview.Views;

namespace EveMultiPreview.Tests;

/// <summary>Wiring and registry checks for "Heavy shield damage" (shield_damage) and "Drones stopped" (drones_stopped),
/// the two derived combat events, and their five settings keys.</summary>
public class MultiboxEventTests
{
    [Theory]
    [InlineData(ShieldWatch.EventKey, "critical", "Heavy shield damage", "Heavy Shield Damage")]
    [InlineData(DroneWatch.EventKey, "warning", "Drones stopped", "Drones Stopped")]
    public void TheEvent_IsDerived_InCombat_AndOffUntilSwitchedOn(string key, string severity, string name, string legacyName)
    {
        var e = AlertEvents.Find(key);
        Assert.Equal(new AlertEventDef(key, severity, "combat"), e);
        Assert.Contains(e, AlertEvents.Derived);
        Assert.False(AlertEvents.IsOptIn(key));

        var s = new AppSettings();
        Assert.False(AlertFields.IsOn(s, key));
        AlertFields.SetOn(s, key, true);
        Assert.True(AlertFields.IsOn(s, key));
        Assert.Equal(name, AlertHub.EventDisplayName(key));
        Assert.Contains($"(\"{key}\",\"{legacyName}\",\"{severity}\",", SourceText.Code("Views", "SettingsWindow.Panels2.cs"));
        Assert.Contains(key, LiveState.EventKeys);
    }

    [Fact]
    public void TheEvents_AreListedBehindStoppedShooting()
    {
        var listed = AlertEvents.Listed.Select(e => e.Key).ToList();
        Assert.Equal(listed.IndexOf("stopped_shooting") + 1, listed.IndexOf(ShieldWatch.EventKey));
        Assert.Equal(listed.IndexOf(ShieldWatch.EventKey) + 1, listed.IndexOf(DroneWatch.EventKey));
        Assert.Equal(listed.IndexOf(DroneWatch.EventKey) + 1, listed.IndexOf("fleet_invite"));
    }

    [Theory]
    [InlineData("alerts.events.shieldPercent", SettingKind.Number, "AppSettings.ShieldDamagePercent")]
    [InlineData("alerts.events.shieldSeconds", SettingKind.Number, "AppSettings.ShieldDamageSeconds")]
    [InlineData("alerts.events.shieldHp", SettingKind.Text, "AppSettings.ShieldHpPerCharacter")]
    [InlineData("alerts.events.dronesStoppedSeconds", SettingKind.Number, "AppSettings.DronesStoppedSeconds")]
    [InlineData("alerts.events.extraDroneNames", SettingKind.Text, "AppSettings.ExtraDroneNames")]
    public void TheCards_BindTheirKey_OnTheEventsPage(string id, SettingKind kind, string binds)
    {
        var card = SettingsRegistry.Settings.Single(d => d.Id == id);
        Assert.Equal((kind, binds), (card.Kind, card.Binds.Single()));
        Assert.Equal(AlertsPages.EventsId, SettingsRegistry.PageOf(card.Id)!.Id);
    }

    [Fact]
    public void TheKeys_HaveTheirDefaults_AndAnOlderFileLoadsThem()
    {
        var s = new AppSettings();
        Assert.Equal((30, 10, "", 10, ""), (s.ShieldDamagePercent, s.ShieldDamageSeconds, s.ShieldHpPerCharacter, s.DronesStoppedSeconds, s.ExtraDroneNames));
        NewKeys.OlderFileLoads("ShieldDamagePercent", x => x.ShieldDamagePercent, 30, x => x.ShieldDamagePercent = 45, 45);
        NewKeys.OlderFileLoads("ShieldDamageSeconds", x => x.ShieldDamageSeconds, 10, x => x.ShieldDamageSeconds = 6, 6);
        NewKeys.OlderFileLoads("ShieldHpPerCharacter", x => x.ShieldHpPerCharacter, "", x => x.ShieldHpPerCharacter = "Main=4500", "Main=4500");
        NewKeys.OlderFileLoads("DronesStoppedSeconds", x => x.DronesStoppedSeconds, 10, x => x.DronesStoppedSeconds = 20, 20);
        NewKeys.OlderFileLoads("ExtraDroneNames", x => x.ExtraDroneNames, "", x => x.ExtraDroneNames = "Custom Drone I", "Custom Drone I");
    }

    [Fact]
    public void TheWords_AreInNineLanguages() => NewKeys.InNineLanguages(
        "L.AlertEvt.shield_damage", "L.AlertEvt.drones_stopped",
        "L.S.alerts.events.shieldPercent", "L.S.alerts.events.shieldPercent.Desc",
        "L.S.alerts.events.shieldSeconds", "L.S.alerts.events.shieldSeconds.Desc",
        "L.S.alerts.events.shieldHp", "L.S.alerts.events.shieldHp.Desc",
        "L.S.alerts.events.dronesStoppedSeconds", "L.S.alerts.events.dronesStoppedSeconds.Desc",
        "L.S.alerts.events.extraDroneNames", "L.S.alerts.events.extraDroneNames.Desc");
}
