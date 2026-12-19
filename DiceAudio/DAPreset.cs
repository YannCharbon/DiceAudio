/*
 * DiceAudio - Copyright (C) 2025 Yann Charbon
 * SPDX-License-Identifier: GPL-3.0-or-later
 *
 * This file is part of DiceAudio, released under the GNU GPL v3.
 * See the LICENSE file in the repository root for details.
 */

using System.Text.Json;

namespace DiceAudio
{
    /// <summary>
    /// Scenario — a whole scenario saved to the catalogue, to be added to any
    /// scenario group. Listed on the Catalogue page rather than the Presets page,
    /// but stored, exported and imported as a preset like the two others.
    /// </summary>
    public enum DAPresetKind { ScenarioItem, Scene, Scenario }

    /// <summary>
    /// A reusable snapshot of a scenario item, scene or scenario, stored in the
    /// preset catalogue. The payload is kept as JSON so inserting always produces
    /// an independent deep copy.
    /// </summary>
    public class DAPreset
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";
        public string Category { get; set; } = "";        // free text, e.g. "Town", "Combat"
        public DAPresetKind Kind { get; set; }
        public string PayloadJson { get; set; } = "";

        /// <summary>
        /// Snapshots a scenario item. <paramref name="resolvedScene"/> is the scene
        /// the item actually plays (see <see cref="DAScenarioGroup.ResolveScene"/>):
        /// a group-local scene is baked into the payload, because the preset may be
        /// inserted into a scenario group where that local scene does not exist.
        /// </summary>
        public static DAPreset FromScenarioItem(DAScenarioItem item, string category = "",
                                                DAScene? resolvedScene = null)
        {
            var payload = item;
            if (item.LocalSceneId != null)
            {
                // Deep copy so flattening the reference never touches the scenario.
                payload = JsonSerializer.Deserialize<DAScenarioItem>(JsonSerializer.Serialize(item))!;
                payload.LocalSceneId = null;
                payload.Scene = resolvedScene == null
                    ? null
                    : JsonSerializer.Deserialize<DAScene>(JsonSerializer.Serialize(resolvedScene));
            }

            return new()
            {
                Name = item.Name,
                Category = category,
                Kind = DAPresetKind.ScenarioItem,
                PayloadJson = JsonSerializer.Serialize(payload),
            };
        }

        /// <summary>
        /// Snapshots a whole scenario. Each item that plays a local scene of
        /// <paramref name="group"/> gets a copy of that scene built in, as an item
        /// preset does, because the scenario may be added to a group where that local
        /// scene does not exist. Scenes played as layers stay references: they are
        /// found by id wherever they are kept.
        /// </summary>
        public static DAPreset FromScenario(DAScenario scenario, DAScenarioGroup? group, string category = "")
        {
            var payload = JsonSerializer.Deserialize<DAScenario>(JsonSerializer.Serialize(scenario))!;
            foreach (var item in payload.Items.Where(i => i.LocalSceneId != null))
            {
                var resolved = group?.LocalScenes.FirstOrDefault(s => s.Id == item.LocalSceneId);
                item.LocalSceneId = null;
                item.Scene = resolved == null
                    ? null
                    : JsonSerializer.Deserialize<DAScene>(JsonSerializer.Serialize(resolved));
            }

            return new()
            {
                Name = scenario.Name,
                Category = category,
                Kind = DAPresetKind.Scenario,
                PayloadJson = JsonSerializer.Serialize(payload),
            };
        }

        /// <summary>Materializes an independent copy of a saved scenario, with fresh Guids everywhere.</summary>
        public DAScenario? ToScenario()
        {
            if (Kind != DAPresetKind.Scenario) return null;
            try
            {
                var scenario = JsonSerializer.Deserialize<DAScenario>(PayloadJson);
                if (scenario == null) return null;
                scenario.Id = Guid.NewGuid();
                foreach (var item in scenario.Items)
                {
                    item.Id = Guid.NewGuid();
                    item.LocalSceneId = null;
                    if (item.Scene != null) RemapScene(item.Scene);
                }
                return scenario;
            }
            catch { return null; }
        }

        public static DAPreset FromScene(DAScene scene, string category = "") => new()
        {
            Name = scene.Name,
            Category = category,
            Kind = DAPresetKind.Scene,
            PayloadJson = JsonSerializer.Serialize(scene),
        };

        /// <summary>Materializes an independent copy with fresh Guids everywhere.</summary>
        public DAScenarioItem? ToScenarioItem()
        {
            if (Kind != DAPresetKind.ScenarioItem) return null;
            try
            {
                var item = JsonSerializer.Deserialize<DAScenarioItem>(PayloadJson);
                if (item == null) return null;
                item.Id = Guid.NewGuid();
                // Presets are self-contained: a local-scene reference from an older
                // payload cannot resolve in the target scenario, so drop it.
                item.LocalSceneId = null;
                if (item.Scene != null) RemapScene(item.Scene);
                return item;
            }
            catch { return null; }
        }

        /// <summary>Materializes an independent copy with fresh Guids everywhere.</summary>
        public DAScene? ToScene()
        {
            if (Kind != DAPresetKind.Scene) return null;
            try
            {
                var scene = JsonSerializer.Deserialize<DAScene>(PayloadJson);
                if (scene == null) return null;
                RemapScene(scene);
                return scene;
            }
            catch { return null; }
        }

        /// <summary>
        /// Gives the scene and all of its children fresh Guids, remapping the
        /// references between them. AudioItemId references into the library are
        /// intentionally preserved.
        /// </summary>
        private static void RemapScene(DAScene scene)
        {
            scene.Id = Guid.NewGuid();
            DiceAudio.Portability.IdRemapper.RenewSceneInternals(scene);
        }
    }
}
