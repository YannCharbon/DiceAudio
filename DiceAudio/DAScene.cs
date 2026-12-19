/*
 * DiceAudio - Copyright (C) 2025 Yann Charbon
 * SPDX-License-Identifier: GPL-3.0-or-later
 *
 * This file is part of DiceAudio, released under the GNU GPL v3.
 * See the LICENSE file in the repository root for details.
 */

namespace DiceAudio
{
    /// <summary>
    /// A layered, cue-driven audio scene: several concurrently-playing layers
    /// (ambience / music / sound effects) whose state changes through an ordered
    /// list of steps. Steps[0] runs when the scene starts; each later step is
    /// triggered by the user pressing "advance".
    /// Plain serializable POCO — persisted both in the scene catalogue and
    /// embedded inside scenario items.
    /// </summary>
    /// <summary>
    /// How a scene is driven live:
    /// Linear — an ordered list of steps advanced one after another.
    /// Contextual — a set of named states (e.g. tavern: fireplace / crowded /
    /// bard / brawl) the user jumps between freely; every switch crossfades
    /// all layers to the target context's per-layer levels.
    /// </summary>
    public enum DASceneMode { Linear, Contextual }

    /// <summary>The links scene layers make between scenes.</summary>
    public static class DASceneReferences
    {
        /// <summary>The scenes this scene plays as layers, directly.</summary>
        public static IEnumerable<Guid> IncludedSceneIds(DAScene scene) =>
            scene.Layers.Where(l => l.IsScene && l.SceneId != null).Select(l => l.SceneId!.Value);

        /// <summary>
        /// Whether playing <paramref name="candidate"/> as a layer of
        /// <paramref name="parent"/> would put a scene inside itself: the candidate
        /// is the parent, or includes it, directly or through other scenes.
        /// </summary>
        public static bool WouldNestInItself(DAScene parent, DAScene candidate, Func<Guid, DAScene?> find)
        {
            var seen = new HashSet<Guid>();
            var pending = new Stack<DAScene>();
            pending.Push(candidate);
            while (pending.Count > 0)
            {
                var scene = pending.Pop();
                if (scene.Id == parent.Id) return true;
                if (!seen.Add(scene.Id)) continue;
                foreach (var id in IncludedSceneIds(scene))
                    if (find(id) is { } included) pending.Push(included);
            }
            return false;
        }
    }

    public class DAScene
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "New scene";

        /// <summary>Free-text category used to organize the scene catalogue (e.g. "Town", "Combat").</summary>
        public string Category { get; set; } = "";

        public DASceneMode Mode { get; set; } = DASceneMode.Linear;

        public List<DASceneLayer> Layers { get; set; } = new();

        /// <summary>Linear mode: Steps[0] runs on start, later steps on "advance".</summary>
        public List<DASceneStep> Steps { get; set; } = new();

        /// <summary>Contextual mode: the selectable states of the scene.</summary>
        public List<DASceneContext> Contexts { get; set; } = new();

        /// <summary>
        /// Contextual mode: the context entered when the scene starts. When null
        /// or referencing a deleted context, the first context is used.
        /// </summary>
        public Guid? DefaultContextId { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public string CueSummary => Mode == DASceneMode.Contextual
            ? $"{Layers.Count} layer(s) · {Contexts.Count} context(s)"
            : $"{Layers.Count} layer(s) · {Steps.Count} step(s)";
    }

    /// <summary>A named state of a contextual scene: which layers play, and how loud.</summary>
    public class DASceneContext
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Context";

        /// <summary>Crossfade duration used when entering this context.</summary>
        public double TransitionSeconds { get; set; } = 3.0;

        public List<DAContextLayerState> LayerStates { get; set; } = new();
    }

    /// <summary>
    /// One layer's state within a context. For Ambience/Music layers, Active
    /// means the layer plays (looping) at <see cref="Volume"/>. For SoundEffect
    /// layers, Active means the random one-shot loop runs, with one-shots
    /// played at <see cref="Volume"/>.
    /// </summary>
    public class DAContextLayerState
    {
        public Guid LayerId { get; set; }
        public bool Active { get; set; } = false;
        public double Volume { get; set; } = 1.0;

        /// <summary>
        /// Scene layers only: the step (linear sub-scene) or context (contextual
        /// sub-scene) the sub-scene plays while this context is active. Null is the
        /// sub-scene's own start: its first step, or its default context.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Guid? SceneCueId { get; set; }
    }

    /// <summary>
    /// What a layer plays. Scene — another scene played whole inside this one, as
    /// a single layer: the parent starts, stops and fades it, and picks which of
    /// its steps or contexts it plays (see <see cref="DASceneLayer.SceneId"/>).
    /// </summary>
    public enum DALayerRole { Ambience, Music, SoundEffect, Scene }

    public class DASceneLayer
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Layer";
        public DALayerRole Role { get; set; } = DALayerRole.Ambience;

        /// <summary>Audio reference + per-usage settings (clip/volume/fade/loop).</summary>
        public DAAudioUsage Audio { get; set; } = new();

        // Random scheduling (used by StartRandom, typically for SoundEffect layers)
        public bool RandomRepeat { get; set; } = true;
        public double RandomMinSeconds { get; set; } = 30;
        public double RandomMaxSeconds { get; set; } = 120;
        /// <summary>Play once immediately when the random loop starts, then wait.</summary>
        public bool FireImmediatelyOnStart { get; set; } = false;

        /// <summary>
        /// Scene layers only: the scene this layer plays, a catalogue scene or a
        /// group-local scene, looked up by id (see <see cref="DiceAudioService.FindScene"/>).
        /// A reference rather than a copy, so editing that scene updates every scene
        /// that includes it. <see cref="Audio"/> is unused for such a layer.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Guid? SceneId { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool IsScene => Role == DALayerRole.Scene;
    }

    /// <summary>What moves a linear scene from one step to the next.</summary>
    public enum DAStepAdvance
    {
        /// <summary>Only the user pressing "advance".</summary>
        Manual,
        /// <summary><see cref="DASceneStep.AdvanceAfterSeconds"/> elapsing from the step's start.</summary>
        AfterDuration,
        /// <summary>The layer named by <see cref="DASceneStep.AdvanceOnLayerEndId"/> reaching its end.</summary>
        OnLayerEnd,
        /// <summary>Every non-looping layer the step started reaching its end — i.e. the longest one.</summary>
        OnAllLayersEnd,
    }

    public class DASceneStep
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Step";               // e.g. "Storm rolls in"
        public List<DASceneCommand> Commands { get; set; } = new();

        /// <summary>
        /// What advances the scene past this step. Defaults to Manual, which is how
        /// linear scenes behaved before automatic advancing existed. Only layers this
        /// step starts without looping can drive it: a looping layer never ends.
        /// </summary>
        public DAStepAdvance AdvanceMode { get; set; } = DAStepAdvance.Manual;

        /// <summary>
        /// The layer whose end advances the step when <see cref="AdvanceMode"/> is
        /// <see cref="DAStepAdvance.OnLayerEnd"/>. Picking the layer explicitly is
        /// what lets a step wait for a chosen one rather than whichever ends first.
        /// </summary>
        public Guid? AdvanceOnLayerEndId { get; set; }

        /// <summary>
        /// Seconds from the moment this step starts before it advances, when
        /// <see cref="AdvanceMode"/> is <see cref="DAStepAdvance.AfterDuration"/>.
        /// Counted from the step's start, so a command's own delay runs inside it.
        /// </summary>
        public double AdvanceAfterSeconds { get; set; } = 10;
    }

    public enum DACommandType
    {
        StartLayer,      // start immediately (DurationSeconds ignored)
        FadeInLayer,     // start at volume 0, ramp to the layer volume over DurationSeconds
        StopLayer,       // stop immediately
        FadeOutLayer,    // ramp to 0 over DurationSeconds, then stop
        SetVolume,       // ramp to TargetVolume over DurationSeconds
        StartRandom,     // start the layer's random one-shot loop
        StopRandom,      // cancel the layer's random one-shot loop
        SceneCue,        // scene layer: move the playing sub-scene to SceneCueId (null = its next step/context)
        JumpToStep,      // linear scene: go back to TargetStepId, which is how a scene loops
    }

    public class DASceneCommand
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public DACommandType Type { get; set; } = DACommandType.FadeInLayer;
        public Guid LayerId { get; set; }

        /// <summary>
        /// Targets every layer that is currently playing instead of
        /// <see cref="LayerId"/>, so one command can clear the scene rather than
        /// needing one per layer. Only meaningful for StopLayer and FadeOutLayer.
        /// </summary>
        public bool AllLayers { get; set; }

        /// <summary>Seconds after the step is triggered before this command runs.</summary>
        public double DelaySeconds { get; set; } = 0;

        /// <summary>Fade/ramp duration (0 = instant).</summary>
        public double DurationSeconds { get; set; } = 2;

        /// <summary>
        /// Volume the layer plays at (0..1): the level reached by
        /// StartLayer / FadeInLayer, and the ramp target of SetVolume.
        /// </summary>
        public double TargetVolume { get; set; } = 1.0;

        /// <summary>
        /// Whether the layer started by this command loops. Null keeps the layer's
        /// own <see cref="DAAudioUsage.Loop"/> setting, which is how scenes written
        /// before this behaved. A non-looping layer raises an end-of-audio event the
        /// step can advance on (see <see cref="DASceneStep.AdvanceOnLayerEndId"/>).
        /// Only meaningful for StartLayer and FadeInLayer.
        /// </summary>
        public bool? Loop { get; set; }

        /// <summary>
        /// Scene layers: the sub-scene's step or context this command plays. For
        /// StartLayer and FadeInLayer, null is the sub-scene's own start (its first
        /// step, or its default context); for SceneCue, null is its next one.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Guid? SceneCueId { get; set; }

        /// <summary>JumpToStep: the step of this scene to go back to.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Guid? TargetStepId { get; set; }

        /// <summary>
        /// JumpToStep: how many times the jump happens before it is skipped and the
        /// step carries on as if it were not there. 0 jumps every time, for a loop
        /// that lasts until the user moves on or stops the scene. Counted from the
        /// moment the scene starts.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public int RepeatCount { get; set; }
    }
}
