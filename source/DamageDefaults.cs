using System.Collections.Generic;
using System.IO;
using BDArmory.Settings;
using HarmonyLib;
using UnityEngine;

// Battle damage defaults (ammo explosions only), set once per settings file.
internal static class DamageDefaults
{
    private const string Marker = "LMP_FIX_BATTLE_DAMAGE_SET";
    private static readonly Dictionary<string, object> values = new Dictionary<string, object>
    {
        { "BATTLEDAMAGE", true }, { "BD_DAMAGE_CHANCE", 5f }, { "BD_DAMAGE_PENETRATION", 0.2f },
        { "BD_PROPULSION", false }, { "BD_AEROPARTS", false }, { "BD_COCKPITS", false }, { "BD_TANKS", false }, { "BD_SUBSYSTEMS", false },
        { "BD_PART_STRENGTH", false }, { "BD_AMMOBINS", true }, { "BD_VOLATILE_AMMO", false }, { "BD_FIRES_ENABLED", false }
    };

    internal static void Apply() => Apply(BDArmorySettings.settingsConfigURL);

    internal static void Apply(string path)
    {
        var root = (File.Exists(path) ? ConfigNode.Load(path) : null) ?? new ConfigNode();
        if (root.HasValue(Marker)) return;
        var node = root.GetNode("BDASettings") ?? root.AddNode("BDASettings");
        foreach (var v in values)
        {
            // BDArmory may already have loaded the file, and it saves from these fields.
            AccessTools.Field(typeof(BDArmorySettings), v.Key).SetValue(null, v.Value);
            node.SetValue(v.Key, System.Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture), true);
        }
        root.SetValue(Marker, "True", true);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        root.Save(path);
        Debug.Log("[BDAMultiplayerFix] battle damage set to ammo explosions only");
    }
}
