using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BDArmory.Bullets;
using BDArmory.Damage;
using BDArmory.Weapons;
using UnityEngine;

// Applies BDA_EXPANSION settings to other weapon packs and repairs references BDArmory Plus can't resolve.
internal static class ExpansionCompat
{
    private static readonly Dictionary<string, string> PathDefaults = new Dictionary<string, string>
    {
        { "fireSoundPath", "BDArmory/Parts/50CalTurret/sounds/shot" },
        { "overheatSoundPath", "BDArmory/Parts/50CalTurret/sounds/turretOverheat" },
        { "explSoundPath", "BDArmory/Sounds/explode1" },
        { "explModelPath", "BDArmory/Models/explosion/explosion" },
    };

    internal static System.Collections.IEnumerator Run()
    {
        // BDArmory reads its bullet list during main-menu start-up.
        while (BulletInfo.bullets == null || BulletInfo.bullets.Count == 0) yield return null;
        var overrides = GameDatabase.Instance.GetConfigNodes("BDA_EXPANSION");
        var packs = new Dictionary<string, List<AvailablePart>>();
        foreach (var ap in PartLoader.LoadedPartsList)
        {
            if (ap?.partPrefab == null || string.IsNullOrEmpty(ap.partUrl)) continue;
            var pack = ap.partUrl.Split('/')[0];
            if (pack == "BDArmory" || !ap.partPrefab.Modules.Cast<PartModule>().Any(IsBdaModule)) continue;
            if (!packs.TryGetValue(pack, out var list)) packs[pack] = list = new List<AvailablePart>();
            list.Add(ap);
        }
        foreach (var kv in packs)
        {
            int set = 0, fixedRefs = 0;
            foreach (var node in overrides.Where(n => n.GetValue("folder") == kv.Key))
                foreach (var pn in node.GetNodes("PART"))
                    foreach (var ap in kv.Value.Where(a => pn.GetValue("name") == "*" || a.name == pn.GetValue("name")))
                        set += ApplyOverride(ap, pn);
            foreach (var ap in kv.Value) fixedRefs += Repair(ap);
            var counts = kv.Value.SelectMany(a => a.partPrefab.Modules.Cast<PartModule>()).Where(IsBdaModule)
                .GroupBy(m => m.moduleName).Select(g => g.Key + " " + g.Count());
            Debug.Log($"[BDAMultiplayerFix] expansion {kv.Key}: {kv.Value.Count} parts ({string.Join(", ", counts)}); {set} settings applied, {fixedRefs} references repaired");
        }
        if (packs.Count == 0) Debug.Log("[BDAMultiplayerFix] no BDArmory expansions found");
    }

    private static bool IsBdaModule(PartModule m) =>
        m != null && !(m is HitpointTracker) && (m.GetType().Namespace ?? "").StartsWith("BDArmory");

    // PART { name = <part or *>  MODULE { name = <module>  index = <nth, optional>  <field> = <value> } }
    private static int ApplyOverride(AvailablePart ap, ConfigNode pn)
    {
        int n = 0;
        foreach (var mn in pn.GetNodes("MODULE"))
        {
            var name = mn.GetValue("name");
            int index = 0;
            mn.TryGetValue("index", ref index);
            var mods = ap.partPrefab.Modules.Cast<PartModule>().Where(m => m.moduleName == name).ToList();
            if (index >= mods.Count) continue;
            var values = new ConfigNode();
            foreach (ConfigNode.Value v in mn.values)
                if (v.name != "name" && v.name != "index")
                {
                    if (mods[index].Fields[v.name] == null) { Debug.LogWarning($"[BDAMultiplayerFix] {ap.name}: {name} has no setting {v.name}"); continue; }
                    values.AddValue(v.name, v.value);
                    n++;
                }
            mods[index].Fields.Load(values);
            Mirror(ap, name, index, values);
        }
        return n;
    }

    private static int Repair(AvailablePart ap)
    {
        int n = 0;
        foreach (var m in ap.partPrefab.Modules.Cast<PartModule>().Where(IsBdaModule).ToList())
        {
            var values = new ConfigNode();
            if (m is ModuleWeapon w && (w.weaponType ?? "ballistic").ToLower() == "ballistic" && !string.IsNullOrEmpty(w.bulletType))
            {
                var names = w.bulletType.Split(';').Select(s => s.Trim()).ToArray();
                bool changed = false;
                for (int b = 0; b < names.Length; b++)
                    if (names[b].Length > 0 && !BulletInfo.bulletNames.Contains(names[b]))
                    {
                        var sub = NearestBullet(names[b]);
                        Debug.Log($"[BDAMultiplayerFix] {ap.name}: bullet {names[b]} unknown to BDArmory, using {sub}");
                        names[b] = sub;
                        changed = true;
                    }
                if (changed) { values.AddValue("bulletType", string.Join("; ", names)); n++; }
            }
            foreach (var p in PathDefaults)
            {
                var f = m.Fields[p.Key];
                if (f == null || !(f.GetValue(m) is string path) || path.Length == 0) continue;
                bool model = p.Key.EndsWith("ModelPath");
                if (model ? GameDatabase.Instance.ExistsModel(path) : GameDatabase.Instance.ExistsAudioClip(path)) continue;
                var sub = SameNameInPack(ap.partUrl.Split('/')[0], path, model) ?? p.Value;
                Debug.Log($"[BDAMultiplayerFix] {ap.name}: {m.moduleName}.{p.Key} {path} missing, using {sub}");
                values.AddValue(p.Key, sub);
                n++;
            }
            if (values.CountValues > 0)
            {
                m.Fields.Load(values);
                Mirror(ap, m.moduleName, ap.partPrefab.Modules.Cast<PartModule>().Where(x => x.moduleName == m.moduleName).ToList().IndexOf(m), values);
            }
        }
        return n;
    }

    // Packs sometimes move a file without updating every part that uses it.
    private static string SameNameInPack(string pack, string path, bool model)
    {
        var file = "/" + path.Split('/').Last();
        var names = model ? GameDatabase.Instance.databaseModel.Select(g => g.name) : GameDatabase.Instance.databaseAudio.Select(c => c.name);
        return names.FirstOrDefault(n => n.StartsWith(pack + "/") && n.EndsWith(file));
    }

    // Same caliber as the number in the missing name where possible, else BDArmory's default bullet.
    private static string NearestBullet(string missing)
    {
        var match = Regex.Match(missing, @"\d+(\.\d+)?");
        if (!match.Success || !float.TryParse(match.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var cal))
            return BulletInfo.defaultBullet.name;
        return BulletInfo.bullets.Where(b => b.name != "def" && b.caliber > 0)
            .OrderBy(b => Mathf.Abs(b.caliber - cal)).Select(b => b.name).FirstOrDefault() ?? BulletInfo.defaultBullet.name;
    }

    // Keeps the part's stored config in step with the prefab.
    private static void Mirror(AvailablePart ap, string module, int index, ConfigNode values)
    {
        var mn = ap.partConfig?.GetNodes("MODULE").Where(x => x.GetValue("name") == module).Skip(index).FirstOrDefault();
        if (mn == null) return;
        foreach (ConfigNode.Value v in values.values) mn.SetValue(v.name, v.value, true);
    }
}
