using LifxCloud.NET.Models;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Housewarming2022
{
    /// <summary>
    /// The party light layout, read from the "Lights" section of appSettings.json and
    /// matched against the lights on the LIFX account by their label in the LIFX app.
    /// </summary>
    class LightRig
    {
        public List<Light> LoungeBulbs { get; private set; }
        public Light Corridor { get; private set; }
        public Strip KitchenStrip { get; private set; }

        /// <summary>Null while no TV strip label is configured (strip not delivered yet).</summary>
        public Strip TvStrip { get; private set; }

        public static LightRig Resolve(IConfigurationSection config, List<Light> lights)
        {
            List<string> missing = new List<string>();

            Light Find(string key, string label)
            {
                if (string.IsNullOrWhiteSpace(label))
                {
                    missing.Add($"{key}: no label configured");
                    return null;
                }
                Light light = lights.FirstOrDefault(l => l.Label == label);
                if (light == null)
                {
                    missing.Add($"{key}: no light labelled '{label}'");
                }
                return light;
            }

            Strip FindStrip(string key, IConfigurationSection section)
            {
                Light light = Find(key, section["Label"]);
                if (!int.TryParse(section["Zones"], out int zones) || zones < 1)
                {
                    missing.Add($"{key}: 'Zones' must be the strip's zone count");
                    return null;
                }
                return light == null ? null : new Strip(light, zones);
            }

            string[] loungeLabels = config.GetSection("LoungeBulbs").GetChildren().Select(c => c.Value).ToArray();
            if (loungeLabels.Length == 0)
            {
                missing.Add("LoungeBulbs: no labels configured");
            }

            LightRig rig = new LightRig
            {
                LoungeBulbs = loungeLabels.Select((label, i) => Find($"LoungeBulbs[{i}]", label)).ToList(),
                Corridor = Find("Corridor", config["Corridor"]),
                KitchenStrip = FindStrip("KitchenStrip", config.GetSection("KitchenStrip")),
            };

            // The TV strip is optional only in the sense that it can be left unconfigured until it arrives.
            // Once a label is set it must resolve like every other light.
            IConfigurationSection tv = config.GetSection("TvStrip");
            if (string.IsNullOrWhiteSpace(tv["Label"]))
            {
                Console.WriteLine("TV strip: no label configured, skipping it.");
            }
            else
            {
                rig.TvStrip = FindStrip("TvStrip", tv);
            }

            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    "Light configuration in appSettings.json doesn't match the LIFX account:\n  " + string.Join("\n  ", missing));
            }

            Console.WriteLine($"Lounge: {string.Join(", ", rig.LoungeBulbs.Select(l => l.Label))}");
            Console.WriteLine($"Corridor: {rig.Corridor.Label}");
            Console.WriteLine($"Kitchen strip: {rig.KitchenStrip.Light.Label} ({rig.KitchenStrip.Zones} zones)");
            if (rig.TvStrip != null)
            {
                Console.WriteLine($"TV strip: {rig.TvStrip.Light.Label} ({rig.TvStrip.Zones} zones)");
            }
            return rig;
        }
    }

    class Strip
    {
        public Light Light { get; }
        public int Zones { get; }

        public Strip(Light light, int zones)
        {
            Light = light;
            Zones = zones;
        }

        /// <summary>
        /// Splits the strip's zones into contiguous ranges ("a-b"), sized in proportion to the given weights.
        /// </summary>
        public List<string> Segments(int[] weights)
        {
            if (weights.Length > Zones)
            {
                throw new ArgumentException($"{Light.Label} has {Zones} zones, can't split into {weights.Length} segments");
            }

            int total = weights.Sum();
            List<string> ranges = new List<string>();
            int start = 0;
            int cumulative = 0;
            for (int i = 0; i < weights.Length; i++)
            {
                cumulative += weights[i];
                // Last segment always ends on the final zone; others end at their proportional boundary,
                // leaving at least one zone for each remaining segment.
                int end = i == weights.Length - 1
                    ? Zones - 1
                    : Math.Min((int)Math.Round((double)Zones * cumulative / total) - 1, Zones - (weights.Length - i));
                end = Math.Max(end, start);
                ranges.Add($"{start}-{end}");
                start = end + 1;
            }
            return ranges;
        }

        public Selector ZoneSelector(string zoneRange) => new Selector.LightId(Light.Id + "|" + zoneRange);
    }
}
