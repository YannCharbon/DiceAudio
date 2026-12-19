/*
 * DiceAudio - Copyright (C) 2025 Yann Charbon
 * SPDX-License-Identifier: GPL-3.0-or-later
 *
 * This file is part of DiceAudio, released under the GNU GPL v3.
 * See the LICENSE file in the repository root for details.
 */

using Plugin.Maui.Audio;

namespace DiceAudio
{
    /// <summary>
    /// Playback engine for a layered <see cref="DAScene"/>.
    ///
    /// StartAsync applies Steps[0]; AdvanceAsync applies the next step; StopAsync
    /// fades everything out. Commands within a step run on independent delays
    /// (fire-and-forget tasks) so a step like "fade out birds over 5 s, then fade
    /// in rain over 5 s" never blocks the advance button. Pending delayed
    /// commands survive step advances (e.g. music scheduled at +30 s still enters
    /// if the user advances at +10 s) and are cancelled only on Stop.
    /// </summary>
    public class DAScenePlayer : IDisposable
    {
        public const float StopFadeSeconds = 2.0f;

        private readonly IAudioManager _audioManager;
        private readonly DiceAudioService _service;
        /// <summary>Master fader of the owning scenario; applied to every layer and one-shot.</summary>
        private readonly DAAudioBus? _bus;
        public DAScene Scene { get; }

        private readonly object _lock = new();
        private readonly Dictionary<Guid, DAAudioPlayer> _layerPlayers = new();
        private readonly Dictionary<Guid, CancellationTokenSource> _randomLoops = new();
        private readonly List<DAAudioPlayer> _oneShots = new();
        private CancellationTokenSource _sessionCts = new();
        private bool _disposed;

        // Contextual mode state
        private Guid? _currentContextId;
        // One ramp per layer at a time: entering a new context cancels the layer's
        // previous ramp so rapid context switches never fight over the volume.
        private readonly Dictionary<Guid, CancellationTokenSource> _layerRamps = new();
        // Per-context volume for SFX one-shots (overrides the layer's own volume).
        private readonly Dictionary<Guid, double> _sfxVolumeOverride = new();

        // Layers the current step must still see end before it advances, used by
        // DAStepAdvance.OnAllLayersEnd. Filled when the step starts — not as each
        // layer starts — so a delayed command cannot let the set empty early.
        private readonly HashSet<Guid> _pendingStepEnds = new();

        // Scene layers: one child player per layer, each on a bus of its own under
        // this scene's, so the layer's fades and volume move the whole sub-scene.
        private sealed class SubScene
        {
            public required DAScenePlayer Player { get; init; }
            public required DAAudioBus Bus { get; init; }
        }
        private readonly Dictionary<Guid, SubScene> _subScenes = new();

        /// <summary>
        /// The scenes this one is playing inside, outermost first. A sub-scene that
        /// is already one of them is never started, so a scene that includes itself,
        /// directly or through others, plays its own audio and stays silent on that
        /// layer instead of nesting without end.
        /// </summary>
        private readonly IReadOnlyList<Guid> _ancestry;

        /// <summary>How deep scenes may nest inside one another.</summary>
        public const int MaxNesting = 6;

        // Incremented each time a step is entered. A timer, a delayed jump or an
        // end-of-layer trigger belongs to one entry of its step: once the scene has
        // left it — even if a loop has brought it back to the same index — it is void.
        private int _stepEntry;

        // How many times each jump command has fired, for JumpToStep's RepeatCount,
        // and when the last jumps happened, to catch a loop that never waits.
        private readonly Dictionary<Guid, int> _jumpCounts = new();
        private readonly Queue<DateTime> _recentJumps = new();
        private const int MaxJumpsInBurst = 20;
        private static readonly TimeSpan JumpBurstWindow = TimeSpan.FromSeconds(2);

        public int CurrentStepIndex { get; private set; } = -1;
        public bool IsPlaying { get; private set; }
        public event Action? StateChanged;

        public DASceneContext? CurrentContext =>
            _currentContextId is Guid id ? Scene.Contexts.FirstOrDefault(c => c.Id == id) : null;

        // Unified "cue" view over steps (linear) / contexts (contextual), used by
        // the UI and the remote-control API.
        public int CurrentCueIndex => Scene.Mode == DASceneMode.Contextual
            ? (CurrentContext is { } c ? Scene.Contexts.IndexOf(c) : -1)
            : CurrentStepIndex;
        public string? CurrentCueName => Scene.Mode == DASceneMode.Contextual
            ? CurrentContext?.Name
            : CurrentStep?.Name;
        public int CueCount => Scene.Mode == DASceneMode.Contextual
            ? Scene.Contexts.Count
            : Scene.Steps.Count;

        public DAScenePlayer(IAudioManager audioManager, DiceAudioService service, DAScene scene,
                             DAAudioBus? bus = null, IReadOnlyList<Guid>? ancestry = null)
        {
            _audioManager = audioManager;
            _service = service;
            Scene = scene;
            _bus = bus;
            _ancestry = ancestry ?? Array.Empty<Guid>();
        }

        public DASceneStep? CurrentStep =>
            CurrentStepIndex >= 0 && CurrentStepIndex < Scene.Steps.Count ? Scene.Steps[CurrentStepIndex] : null;

        public DASceneStep? NextStep =>
            CurrentStepIndex + 1 < Scene.Steps.Count ? Scene.Steps[CurrentStepIndex + 1] : null;

        public bool IsLayerAudible(Guid layerId)
        {
            lock (_lock)
            {
                if (_subScenes.TryGetValue(layerId, out var sub)) return sub.Player.IsPlaying;
                return _layerPlayers.TryGetValue(layerId, out var p) && p.IsPlaying;
            }
        }

        /// <summary>The player of a scene layer while it plays, for the editor to show where it stands.</summary>
        public DAScenePlayer? SubScenePlayer(Guid layerId)
        {
            lock (_lock)
                return _subScenes.TryGetValue(layerId, out var sub) ? sub.Player : null;
        }

        public bool IsRandomLoopRunning(Guid layerId)
        {
            lock (_lock)
                return _randomLoops.ContainsKey(layerId);
        }

        // ── Transport ────────────────────────────────────────────────────────

        /// <summary>(Re)starts the scene: step 0 (linear) or the first context (contextual).</summary>
        public async Task StartAsync()
        {
            await StopAsync(0.3f);          // quick reset if something was running
            _sessionCts = new CancellationTokenSource();
            CurrentStepIndex = -1;
            IsPlaying = true;
            ResetJumps();

            if (Scene.Mode == DASceneMode.Contextual)
            {
                // Enter the item's chosen default context; fall back to the first
                // one if none is set or it was since deleted.
                var target = Scene.Contexts.FirstOrDefault(c => c.Id == Scene.DefaultContextId)
                             ?? Scene.Contexts.FirstOrDefault();
                if (target != null) await EnterContextAsync(target);
                return;
            }

            await AdvanceAsync();
        }

        /// <summary>
        /// Linear: triggers the next step (no-op past the last step).
        /// Contextual: cycles to the next context.
        /// </summary>
        public Task AdvanceAsync() => AdvanceAsync(keepPlayingLayers: false);

        /// <param name="keepPlayingLayers">
        /// Set when a loop jumps back to the step: a layer the step starts that is
        /// still playing carries on at the step's level instead of starting over,
        /// so an ambience runs on seamlessly through every pass of the loop.
        /// </param>
        private async Task AdvanceAsync(bool keepPlayingLayers)
        {
            if (Scene.Mode == DASceneMode.Contextual)
            {
                if (Scene.Contexts.Count == 0) return;
                int index = CurrentContext is { } c ? Scene.Contexts.IndexOf(c) : -1;
                await EnterContextAsync(Scene.Contexts[(index + 1) % Scene.Contexts.Count]);
                return;
            }

            if (CurrentStepIndex + 1 >= Scene.Steps.Count) return;
            CurrentStepIndex++;
            IsPlaying = true;

            var step = Scene.Steps[CurrentStepIndex];
            var ct = _sessionCts.Token;
            int entry = Interlocked.Increment(ref _stepEntry);

            lock (_lock)
            {
                _pendingStepEnds.Clear();
                if (step.AdvanceMode == DAStepAdvance.OnAllLayersEnd)
                    foreach (var command in step.Commands)
                        if (command.Type is DACommandType.StartLayer or DACommandType.FadeInLayer
                            && !CommandLoops(command))
                            _pendingStepEnds.Add(command.LayerId);
            }
            foreach (var command in step.Commands)
                _ = RunCommandAsync(command, ct, entry, keepPlayingLayers);

            if (step.AdvanceMode == DAStepAdvance.AfterDuration)
                _ = AdvanceAfterDelayAsync(entry, step.AdvanceAfterSeconds, ct);

            StateChanged?.Invoke();
        }

        /// <summary>
        /// Advances the scene a fixed time after the step started. Voided if the scene
        /// stops, or if the step was left in the meantime — by the user advancing
        /// manually or by another trigger — so it can never advance twice.
        /// </summary>
        private async Task AdvanceAfterDelayAsync(int armedEntry, double seconds, CancellationToken ct)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, seconds)), ct);
            }
            catch (TaskCanceledException) { return; }

            if (ct.IsCancellationRequested) return;
            if (Scene.Mode != DASceneMode.Linear) return;
            if (!IsPlaying || _stepEntry != armedEntry) return;
            if (CurrentStep?.AdvanceMode != DAStepAdvance.AfterDuration) return;

            await AdvanceAsync();
        }

        /// <summary>
        /// Jumps to a specific step. Intermediate steps are applied with their
        /// delays skipped and fades shortened so the scene lands in the right
        /// state quickly; the target step plays with full fidelity.
        /// </summary>
        public Task GoToStepAsync(int stepIndex)
        {
            // A jump the user asks for starts every loop afresh.
            ResetJumps();
            return GoToStepAsync(stepIndex, keepPlayingLayers: false);
        }

        private async Task GoToStepAsync(int stepIndex, bool keepPlayingLayers)
        {
            if (Scene.Mode == DASceneMode.Contextual)
            {
                if (stepIndex >= 0 && stepIndex < Scene.Contexts.Count)
                    await EnterContextAsync(Scene.Contexts[stepIndex]);
                return;
            }

            if (stepIndex < 0 || stepIndex >= Scene.Steps.Count) return;

            if (!IsPlaying)
            {
                // Starting cold: nothing of the earlier steps should be heard, so the
                // entering state is worked out on paper and applied in one go rather
                // than by replaying their cues.
                await StopAsync(0.3f);
                _sessionCts = new CancellationTokenSource();
                CurrentStepIndex = stepIndex - 1;
                IsPlaying = true;
                await RestoreStateForStepAsync(stepIndex, _sessionCts.Token);
            }
            else if (stepIndex <= CurrentStepIndex)
            {
                // Backwards mid-play: the layers are kept and brought to the entering
                // state rather than cut, so the target step's own fades still have
                // something to fade.
                await ReconcileStateForStepAsync(stepIndex, keepPlayingLayers);
            }
            else
            {
                // Forward jump mid-play: the skipped steps' cues still run, shorn of
                // their delays, so the scene lands where those steps would leave it.
                var forwardCt = _sessionCts.Token;
                while (CurrentStepIndex < stepIndex - 1 && !forwardCt.IsCancellationRequested)
                {
                    CurrentStepIndex++;
                    foreach (var command in Scene.Steps[CurrentStepIndex].Commands)
                    {
                        // A skipped step's loop is not taken: the jump is where we are going.
                        if (command.Type == DACommandType.JumpToStep) continue;
                        _ = RunCommandAsync(Compress(command), forwardCt, _stepEntry, keepPlayingLayers: false);
                    }
                }
            }

            var ct = _sessionCts.Token;
            if (!ct.IsCancellationRequested)
                await AdvanceAsync(keepPlayingLayers);
        }

        /// <summary>
        /// Jumps to the step of the current entry's JumpToStep command, a moment after
        /// the step that holds it began.
        /// </summary>
        private async Task RunJumpAsync(DASceneCommand command, int entry)
        {
            if (Scene.Mode != DASceneMode.Linear) return;
            if (!IsPlaying || _stepEntry != entry) return;      // the step has been left

            int target = Scene.Steps.FindIndex(s => s.Id == command.TargetStepId);
            if (target < 0) return;
            int from = CurrentStepIndex;

            lock (_lock)
            {
                _jumpCounts.TryGetValue(command.Id, out int done);
                if (command.RepeatCount > 0 && done >= command.RepeatCount) return;   // the loop is over
                _jumpCounts[command.Id] = done + 1;

                // A loop whose steps never wait would jump without end and starve the
                // app: past a burst of jumps, the scene stays where it is.
                var now = DateTime.UtcNow;
                while (_recentJumps.Count > 0 && now - _recentJumps.Peek() > JumpBurstWindow)
                    _recentJumps.Dequeue();
                if (_recentJumps.Count >= MaxJumpsInBurst)
                {
                    System.Diagnostics.Debug.WriteLine($"Scene \"{Scene.Name}\": a loop jumped too often without waiting and was stopped.");
                    return;
                }
                _recentJumps.Enqueue(now);

                // Each pass of this loop starts the loops nested inside it afresh, so
                // an inner "repeat 3 times" repeats 3 times on every outer pass.
                for (int i = Math.Max(0, target); i < from && i < Scene.Steps.Count; i++)
                    foreach (var inner in Scene.Steps[i].Commands)
                        if (inner.Type == DACommandType.JumpToStep)
                            _jumpCounts.Remove(inner.Id);
            }

            await GoToStepAsync(target, keepPlayingLayers: true);
        }

        private void ResetJumps()
        {
            lock (_lock)
            {
                _jumpCounts.Clear();
                _recentJumps.Clear();
            }
        }

        /// <summary>What the simulation says a layer should be doing on entry.</summary>
        private sealed class LayerEntryState
        {
            public bool Playing;
            public double Volume = 1.0;
            public bool? Loop;
            public bool Random;
            /// Scene layers: the step or context the sub-scene is on (null: its start).
            public Guid? Cue;
        }

        /// <summary>
        /// Works out, without playing anything, where the layers stand once the steps
        /// before <paramref name="stepIndex"/> have run — then applies that state
        /// instantly.
        ///
        /// The target step's own stop cues are folded into the simulation on purpose.
        /// Starting a layer only so the step being jumped to can immediately fade it
        /// out is exactly the artefact this avoids: from a standing start there is
        /// nothing to fade, so those cues should simply find nothing to act on.
        /// </summary>
        private async Task RestoreStateForStepAsync(int stepIndex, CancellationToken ct)
        {
            var entry = SimulateEntryState(stepIndex);
            var starts = new List<Task>();

            foreach (var (layerId, state) in entry)
            {
                var layer = Scene.Layers.FirstOrDefault(l => l.Id == layerId);
                if (layer == null) continue;

                if (state.Playing)
                    starts.Add(StartLayerAsync(layer, 0, state.Volume, ct, state.Loop, state.Cue));
                if (state.Random && !layer.IsScene)
                    StartRandomLoop(layer, ct);
            }

            if (starts.Count > 0) await Task.WhenAll(starts);
        }

        /// <summary>Fade used on a backward jump for a layer the target step does not stop itself.</summary>
        private const double BackwardJumpFadeSeconds = 1.0;

        /// <summary>
        /// Brings the playing scene to where it stands just before
        /// <paramref name="stepIndex"/>, without stopping it first. A layer that should
        /// still play keeps playing; a layer that should not is left to the target
        /// step when that step stops it — so its fade-out plays at its own length —
        /// and faded out briefly otherwise. A layer the target step would stop is not
        /// started only to be faded out at once.
        /// </summary>
        /// <param name="keepTargetStarts">
        /// A loop coming back: a layer the target step starts itself is left playing
        /// for that step's command to carry on, rather than faded out to be started over.
        /// </param>
        private async Task ReconcileStateForStepAsync(int stepIndex, bool keepTargetStarts = false)
        {
            // The delayed cues and random loops of the steps being left go; the
            // layer players are not tied to the session, so they keep playing.
            var previous = _sessionCts;
            _sessionCts = new CancellationTokenSource();
            previous.Cancel();
            var ct = _sessionCts.Token;

            Dictionary<Guid, DAAudioPlayer> playing;
            Dictionary<Guid, SubScene> playingScenes;
            lock (_lock)
            {
                foreach (var cts in _randomLoops.Values) cts.Cancel();
                _randomLoops.Clear();
                playing = new Dictionary<Guid, DAAudioPlayer>(_layerPlayers);
                playingScenes = new Dictionary<Guid, SubScene>(_subScenes);
            }

            CurrentStepIndex = stepIndex - 1;

            var entry = SimulateEntryState(stepIndex, foldTargetStops: false);
            var targetStops = Scene.Steps[stepIndex].Commands
                .Where(c => c.Type is DACommandType.StopLayer or DACommandType.FadeOutLayer)
                .ToList();
            bool TargetStops(Guid layerId) => targetStops.Any(c => c.AllLayers || c.LayerId == layerId);
            var targetStarts = keepTargetStarts
                ? Scene.Steps[stepIndex].Commands
                    .Where(c => c.Type is DACommandType.StartLayer or DACommandType.FadeInLayer)
                    .Select(c => c.LayerId)
                    .ToHashSet()
                : new HashSet<Guid>();

            var starts = new List<Task>();
            var handled = new HashSet<Guid>();

            foreach (var (layerId, player) in playing)
            {
                bool wanted = entry.TryGetValue(layerId, out var state) && state.Playing;

                if (targetStarts.Contains(layerId) && player.IsPlaying)
                {
                    // The target step's own command carries it on.
                    handled.Add(layerId);
                }
                else if (wanted && player.IsPlaying)
                {
                    if (state!.Loop is bool loop) player.Loop = loop;
                    _ = player.RampVolumeAsync(Math.Clamp(state.Volume, 0.0, 1.0), 0.3, ct);
                    handled.Add(layerId);
                }
                else if (TargetStops(layerId))
                {
                    // The target step fades it out itself, at the length it asks for.
                    handled.Add(layerId);
                }
                else if (!wanted)
                {
                    _ = StopLayerAsync(layerId, BackwardJumpFadeSeconds);
                    handled.Add(layerId);
                }
                // Otherwise it is wanted but its audio has ended: started again below.
            }

            foreach (var (layerId, sub) in playingScenes)
            {
                bool wanted = entry.TryGetValue(layerId, out var state) && state.Playing;

                if (targetStarts.Contains(layerId))
                {
                    handled.Add(layerId);
                }
                else if (wanted)
                {
                    // The sub-scene carries on, brought to the level and the cue it
                    // would have on entry.
                    _ = sub.Bus.RampVolumeAsync(state!.Volume, 0.3, ct);
                    _ = MoveSubSceneToCueAsync(sub.Player, state.Cue);
                    handled.Add(layerId);
                }
                else if (TargetStops(layerId))
                {
                    handled.Add(layerId);
                }
                else
                {
                    _ = StopLayerAsync(layerId, BackwardJumpFadeSeconds);
                    handled.Add(layerId);
                }
            }

            foreach (var (layerId, state) in entry)
            {
                var layer = Scene.Layers.FirstOrDefault(l => l.Id == layerId);
                if (layer == null) continue;

                if (state.Playing && !handled.Contains(layerId) && !TargetStops(layerId))
                    starts.Add(StartLayerAsync(layer, 0, state.Volume, ct, state.Loop, state.Cue));
                if (state.Random && !layer.IsScene)
                    StartRandomLoop(layer, ct);
            }

            if (starts.Count > 0) await Task.WhenAll(starts);
        }

        private Dictionary<Guid, LayerEntryState> SimulateEntryState(int stepIndex, bool foldTargetStops = true)
        {
            var state = new Dictionary<Guid, LayerEntryState>();

            LayerEntryState For(Guid id)
            {
                if (!state.TryGetValue(id, out var existing))
                    state[id] = existing = new LayerEntryState();
                return existing;
            }

            void Apply(DASceneCommand command, bool stopsOnly)
            {
                bool isStop = command.Type is DACommandType.StopLayer or DACommandType.FadeOutLayer;
                if (stopsOnly && !isStop) return;

                switch (command.Type)
                {
                    case DACommandType.StartLayer:
                    case DACommandType.FadeInLayer:
                        var started = For(command.LayerId);
                        started.Playing = true;
                        started.Volume = command.TargetVolume;
                        started.Loop = command.Loop;
                        started.Cue = command.SceneCueId;
                        break;

                    case DACommandType.SceneCue:
                        // "Next" cannot be worked out on paper; a named cue can.
                        if (command.SceneCueId is Guid cue && state.TryGetValue(command.LayerId, out var moved) && moved.Playing)
                            moved.Cue = cue;
                        break;

                    case DACommandType.StopLayer:
                    case DACommandType.FadeOutLayer:
                        if (command.AllLayers)
                        {
                            foreach (var each in state.Values) each.Playing = false;
                        }
                        else
                        {
                            For(command.LayerId).Playing = false;
                        }
                        break;

                    case DACommandType.SetVolume:
                        For(command.LayerId).Volume = command.TargetVolume;
                        break;

                    case DACommandType.StartRandom:
                        For(command.LayerId).Random = true;
                        break;

                    case DACommandType.StopRandom:
                        For(command.LayerId).Random = false;
                        break;
                }
            }

            // Ordered by delay so cues within a step resolve the way they would play.
            for (int i = 0; i < stepIndex; i++)
                foreach (var command in Scene.Steps[i].Commands.OrderBy(c => c.DelaySeconds))
                    Apply(command, stopsOnly: false);

            if (foldTargetStops)
                foreach (var command in Scene.Steps[stepIndex].Commands.OrderBy(c => c.DelaySeconds))
                    Apply(command, stopsOnly: true);

            return state;
        }

        // ── Contextual mode ──────────────────────────────────────────────────

        /// <summary>
        /// Smoothly transitions the scene into the given context: every layer is
        /// concurrently crossfaded to its state in the target context (start /
        /// ramp / fade-out), and SFX random loops are started or stopped.
        /// Also starts the scene when called while stopped.
        /// </summary>
        public async Task EnterContextAsync(DASceneContext context)
        {
            if (!Scene.Contexts.Contains(context)) return;

            if (!IsPlaying)
            {
                _sessionCts = new CancellationTokenSource();
                IsPlaying = true;
            }
            _currentContextId = context.Id;
            var sessionCt = _sessionCts.Token;
            double fade = Math.Max(0, context.TransitionSeconds);
            StateChanged?.Invoke();

            var transitions = new List<Task>();
            foreach (var layer in Scene.Layers)
            {
                var state = context.LayerStates.FirstOrDefault(s => s.LayerId == layer.Id);
                bool active = state?.Active ?? false;
                double volume = Math.Clamp(state?.Volume ?? 0, 0, 1);

                if (layer.IsScene)
                {
                    transitions.Add(EnterContextSubSceneAsync(layer, active, volume, state?.SceneCueId,
                                                              fade, ReplaceLayerRamp(layer.Id, sessionCt)));
                    continue;
                }

                if (layer.Role == DALayerRole.SoundEffect)
                {
                    // SFX layers: context controls the random one-shot loop.
                    lock (_lock) _sfxVolumeOverride[layer.Id] = volume;
                    if (active)
                    {
                        if (!IsRandomLoopRunning(layer.Id))
                            StartRandomLoop(layer, sessionCt);
                    }
                    else
                    {
                        StopRandomLoop(layer.Id);
                    }
                    continue;
                }

                // Ambience/Music layers: crossfade to the target volume.
                var ct = ReplaceLayerRamp(layer.Id, sessionCt);

                DAAudioPlayer? player;
                lock (_lock) _layerPlayers.TryGetValue(layer.Id, out player);

                if (active && player != null)
                {
                    transitions.Add(player.RampVolumeAsync(volume, fade, ct));
                }
                else if (active)
                {
                    transitions.Add(StartLayerAsync(layer, fade, volume, ct));
                }
                else if (player != null)
                {
                    var toStop = player;
                    var layerId = layer.Id;
                    transitions.Add(Task.Run(async () =>
                    {
                        await toStop.RampVolumeAsync(0, fade, ct);
                        if (ct.IsCancellationRequested) return;   // a newer context reclaimed this layer
                        lock (_lock)
                        {
                            if (_layerPlayers.TryGetValue(layerId, out var current) && current == toStop)
                                _layerPlayers.Remove(layerId);
                        }
                        toStop.Dispose();
                    }));
                }
            }

            try { await Task.WhenAll(transitions); }
            catch (TaskCanceledException) { /* superseded by a newer transition */ }
            StateChanged?.Invoke();
        }

        /// <summary>
        /// A scene layer's part of a context switch: the sub-scene is started, faded
        /// to its level and moved to the context's cue, or faded out and stopped.
        /// </summary>
        private async Task EnterContextSubSceneAsync(DASceneLayer layer, bool active, double volume,
                                                     Guid? cue, double fade, CancellationToken ct)
        {
            SubScene? sub;
            lock (_lock) _subScenes.TryGetValue(layer.Id, out sub);

            if (active && sub != null)
            {
                // In a context, no cue means the sub-scene's own start.
                _ = MoveSubSceneToCueAsync(sub.Player, cue, startIfNull: true);
                await sub.Bus.RampVolumeAsync(volume, fade, ct);
            }
            else if (active)
            {
                await StartLayerAsync(layer, fade, volume, ct, sceneCueId: cue);
            }
            else if (sub != null)
            {
                await sub.Bus.RampVolumeAsync(0, fade, ct);
                if (ct.IsCancellationRequested) return;   // a newer context reclaimed this layer
                lock (_lock)
                {
                    if (!_subScenes.TryGetValue(layer.Id, out var current) || current != sub) return;
                    _subScenes.Remove(layer.Id);
                }
                await DisposeSubSceneAsync(sub, 0);
            }
        }

        /// <summary>
        /// Applies a layer volume immediately to the running scene (editor slider
        /// while previewing). Ambience/Music: sets the active player's volume;
        /// SoundEffect: updates the one-shot override used by the next one-shots.
        /// Does not touch the persisted context state — the caller owns that.
        /// </summary>
        public void SetLayerVolumeLive(DASceneLayer layer, double volume)
        {
            volume = Math.Clamp(volume, 0.0, 1.0);

            if (layer.Role == DALayerRole.SoundEffect)
            {
                lock (_lock) _sfxVolumeOverride[layer.Id] = volume;
                return;
            }

            DAAudioPlayer? player;
            SubScene? sub;
            lock (_lock)
            {
                _subScenes.TryGetValue(layer.Id, out sub);
                // Cancel any in-flight crossfade ramp so it doesn't keep
                // overwriting the value we are about to set.
                if (_layerRamps.TryGetValue(layer.Id, out var ramp))
                {
                    ramp.Cancel();
                    _layerRamps.Remove(layer.Id);
                }
                _layerPlayers.TryGetValue(layer.Id, out player);
            }
            if (player != null)
                player.Volume = volume;
            if (sub != null)
                sub.Bus.Volume = volume;
        }

        /// <summary>Cancels the layer's previous volume ramp and issues a token for the new one.</summary>
        private CancellationToken ReplaceLayerRamp(Guid layerId, CancellationToken sessionCt)
        {
            lock (_lock)
            {
                if (_layerRamps.TryGetValue(layerId, out var old)) old.Cancel();
                var cts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
                _layerRamps[layerId] = cts;
                return cts.Token;
            }
        }

        private static DASceneCommand Compress(DASceneCommand c) => new()
        {
            Type = c.Type,
            LayerId = c.LayerId,
            DelaySeconds = 0,
            DurationSeconds = Math.Min(c.DurationSeconds, 0.5),
            TargetVolume = c.TargetVolume,
            Loop = c.Loop,
            AllLayers = c.AllLayers,
            SceneCueId = c.SceneCueId,
            TargetStepId = c.TargetStepId,
            RepeatCount = c.RepeatCount,
            Id = c.Id,
        };

        /// <summary>Fades out all layers, cancels pending commands and random loops.</summary>
        public async Task StopAsync(float fadeSeconds = StopFadeSeconds)
        {
            _sessionCts.Cancel();

            List<DAAudioPlayer> layers;
            List<DAAudioPlayer> shots;
            List<SubScene> scenes;
            lock (_lock)
            {
                layers = _layerPlayers.Values.ToList();
                _layerPlayers.Clear();
                scenes = _subScenes.Values.ToList();
                _subScenes.Clear();
                shots = _oneShots.ToList();
                _oneShots.Clear();
                foreach (var cts in _randomLoops.Values) cts.Cancel();
                _randomLoops.Clear();
                foreach (var cts in _layerRamps.Values) cts.Cancel();
                _layerRamps.Clear();
                _sfxVolumeOverride.Clear();
                _pendingStepEnds.Clear();
            }
            _currentContextId = null;

            await Task.WhenAll(layers.Concat(shots).Select(async p =>
            {
                await p.FadeOutAndStopAsync(fadeSeconds);
                p.Dispose();
            }).Concat(scenes.Select(sub => DisposeSubSceneAsync(sub, fadeSeconds))));

            CurrentStepIndex = -1;
            IsPlaying = false;
            StateChanged?.Invoke();
        }

        // ── Command execution ────────────────────────────────────────────────

        private async Task RunCommandAsync(DASceneCommand command, CancellationToken ct, int entry,
                                           bool keepPlayingLayers)
        {
            try
            {
                if (command.DelaySeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(command.DelaySeconds), ct);
                if (ct.IsCancellationRequested) return;

                if (command.Type == DACommandType.JumpToStep)
                {
                    // Off this task: the jump cancels the session this command runs in.
                    _ = Task.Run(() => RunJumpAsync(command, entry));
                    return;
                }

                // An "all layers" stop names no layer, so resolve the target first
                // and only require one for the commands that actually need it.
                if (command.AllLayers
                    && command.Type is DACommandType.StopLayer or DACommandType.FadeOutLayer)
                {
                    await StopAllLayersAsync(command.Type == DACommandType.StopLayer
                        ? 0
                        : command.DurationSeconds);
                    StateChanged?.Invoke();
                    return;
                }

                var layer = Scene.Layers.FirstOrDefault(l => l.Id == command.LayerId);
                if (layer == null) return;

                if (layer.IsScene)
                {
                    await RunSubSceneCommandAsync(layer, command, ct, keepPlayingLayers);
                    StateChanged?.Invoke();
                    return;
                }

                // Coming back round a loop, a layer still playing carries on.
                if (keepPlayingLayers
                    && command.Type is DACommandType.StartLayer or DACommandType.FadeInLayer
                    && await ContinueLayerAsync(layer, command, ct))
                {
                    StateChanged?.Invoke();
                    return;
                }

                switch (command.Type)
                {
                    case DACommandType.StartLayer:
                        await StartLayerAsync(layer, 0, command.TargetVolume, ct, command.Loop);
                        break;
                    case DACommandType.FadeInLayer:
                        await StartLayerAsync(layer, command.DurationSeconds, command.TargetVolume, ct, command.Loop);
                        break;
                    case DACommandType.StopLayer:
                        await StopLayerAsync(layer.Id, 0);
                        break;
                    case DACommandType.FadeOutLayer:
                        await StopLayerAsync(layer.Id, command.DurationSeconds);
                        break;
                    case DACommandType.SetVolume:
                        {
                            DAAudioPlayer? player;
                            lock (_lock) _layerPlayers.TryGetValue(layer.Id, out player);
                            if (player != null)
                                await player.RampVolumeAsync(command.TargetVolume, command.DurationSeconds, ct);
                            break;
                        }
                    case DACommandType.StartRandom:
                        StartRandomLoop(layer, ct);
                        break;
                    case DACommandType.StopRandom:
                        StopRandomLoop(layer.Id);
                        break;
                }

                StateChanged?.Invoke();
            }
            catch (TaskCanceledException) { /* scene stopped while waiting */ }
        }

        /// <summary>
        /// Keeps a layer that is still playing when a loop brings the scene back to
        /// the step that starts it: it moves to the step's level and loop setting and
        /// arms the step's end trigger again. False when the layer is not playing, and
        /// the command then starts it as usual.
        /// </summary>
        private async Task<bool> ContinueLayerAsync(DASceneLayer layer, DASceneCommand command, CancellationToken ct)
        {
            DAAudioPlayer? player;
            lock (_lock) _layerPlayers.TryGetValue(layer.Id, out player);
            if (player == null || !player.IsPlaying) return false;

            if (command.Loop is bool loop) player.Loop = loop;
            if (!player.Loop) ArmStepAdvance(layer.Id, player, ct);
            double ramp = command.Type == DACommandType.FadeInLayer ? command.DurationSeconds : 0.3;
            await player.RampVolumeAsync(Math.Clamp(command.TargetVolume, 0.0, 1.0), ramp, ct);
            return true;
        }

        // ── Scene layers ─────────────────────────────────────────────────────

        private async Task RunSubSceneCommandAsync(DASceneLayer layer, DASceneCommand command, CancellationToken ct,
                                                   bool keepPlayingLayers)
        {
            SubScene? sub;
            lock (_lock) _subScenes.TryGetValue(layer.Id, out sub);

            switch (command.Type)
            {
                case DACommandType.StartLayer:
                case DACommandType.FadeInLayer:
                    double fade = command.Type == DACommandType.FadeInLayer ? command.DurationSeconds : 0;
                    if (sub != null)
                    {
                        // Already playing: it is not started over, only moved to the
                        // cue and the level the command asks for. Coming back round a
                        // loop, it is not even moved: it carries on where it is.
                        if (!keepPlayingLayers)
                            _ = MoveSubSceneToCueAsync(sub.Player, command.SceneCueId, startIfNull: true);
                        await sub.Bus.RampVolumeAsync(command.TargetVolume, Math.Max(fade, 0.3), ct);
                    }
                    else
                    {
                        await StartLayerAsync(layer, fade, command.TargetVolume, ct, sceneCueId: command.SceneCueId);
                    }
                    break;
                case DACommandType.StopLayer:
                    await StopLayerAsync(layer.Id, 0);
                    break;
                case DACommandType.FadeOutLayer:
                    await StopLayerAsync(layer.Id, command.DurationSeconds);
                    break;
                case DACommandType.SetVolume:
                    if (sub != null) await sub.Bus.RampVolumeAsync(command.TargetVolume, command.DurationSeconds, ct);
                    break;
                case DACommandType.SceneCue:
                    // Moves a sub-scene that plays; one that does not is left alone.
                    if (sub != null)
                    {
                        if (command.SceneCueId is Guid cue) await MoveSubSceneToCueAsync(sub.Player, cue);
                        else await sub.Player.AdvanceAsync();
                    }
                    break;
            }
        }

        /// <summary>
        /// The scene a scene layer plays, or null when it has none, it no longer
        /// exists, or playing it would nest a scene inside itself or too deep.
        /// </summary>
        private DAScene? ResolveSubScene(DASceneLayer layer)
        {
            if (layer.SceneId is not Guid id) return null;
            if (id == Scene.Id || _ancestry.Contains(id)) return null;
            if (_ancestry.Count + 1 >= MaxNesting) return null;
            return _service.FindScene(id);
        }

        private async Task StartSubSceneAsync(DASceneLayer layer, double fadeSeconds, double targetVolume,
                                              CancellationToken ct, Guid? cue)
        {
            await StopLayerAsync(layer.Id, 0);   // replace any previous instance

            var scene = ResolveSubScene(layer);
            if (scene == null) return;

            var bus = new DAAudioBus(_bus) { Volume = fadeSeconds > 0 ? 0 : Math.Clamp(targetVolume, 0.0, 1.0) };
            var ancestry = _ancestry.Append(Scene.Id).ToList();
            var sub = new SubScene
            {
                Player = new DAScenePlayer(_audioManager, _service, scene, bus, ancestry),
                Bus = bus,
            };
            sub.Player.StateChanged += OnSubSceneStateChanged;

            lock (_lock)
            {
                // Same race as an audio layer: never register after the scene stopped.
                if (ct.IsCancellationRequested)
                {
                    sub.Player.StateChanged -= OnSubSceneStateChanged;
                    sub.Player.Dispose();
                    bus.Detach();
                    return;
                }
                _subScenes[layer.Id] = sub;
            }

            // The fade-in runs alongside the sub-scene's own start, which may take a
            // while: a contextual scene's start lasts as long as its first transition.
            var starting = sub.Player.StartAtCueAsync(cue);
            if (fadeSeconds > 0)
                await bus.RampVolumeAsync(targetVolume, fadeSeconds, ct);
            await starting;
        }

        /// <summary>
        /// Moves a playing sub-scene to a step or context of its own. Null moves it
        /// back to its start only when <paramref name="startIfNull"/> is set, and
        /// otherwise leaves it where it is. Nothing happens when it is already there.
        /// </summary>
        private static Task MoveSubSceneToCueAsync(DAScenePlayer player, Guid? cue, bool startIfNull = false)
        {
            if (cue == null && !startIfNull) return Task.CompletedTask;
            var target = cue ?? player.StartCueId;
            if (target == null || target == player.CurrentCueId) return Task.CompletedTask;
            return player.GoToCueAsync(target.Value);
        }

        private void OnSubSceneStateChanged() => StateChanged?.Invoke();

        private async Task DisposeSubSceneAsync(SubScene sub, double fadeSeconds)
        {
            sub.Player.StateChanged -= OnSubSceneStateChanged;
            await sub.Player.StopAsync((float)fadeSeconds);
            sub.Player.Dispose();
            sub.Bus.Detach();
        }

        /// <summary>The id of the step or context this scene is on, or null when it is stopped.</summary>
        public Guid? CurrentCueId => Scene.Mode == DASceneMode.Contextual ? CurrentContext?.Id : CurrentStep?.Id;

        /// <summary>Where the scene starts: its first step, or its default context.</summary>
        public Guid? StartCueId => Scene.Mode == DASceneMode.Contextual
            ? (Scene.Contexts.FirstOrDefault(c => c.Id == Scene.DefaultContextId) ?? Scene.Contexts.FirstOrDefault())?.Id
            : Scene.Steps.FirstOrDefault()?.Id;

        /// <summary>Starts the scene on a step or context of its own; null, or one that no longer exists, starts it as usual.</summary>
        public async Task StartAtCueAsync(Guid? cue)
        {
            if (cue is Guid id && id != StartCueId && HasCue(id))
            {
                await StopAsync(0.3f);
                ResetJumps();
                await GoToCueAsync(id);
                return;
            }
            await StartAsync();
        }

        /// <summary>Jumps to the step or context with this id, starting the scene if needed.</summary>
        public Task GoToCueAsync(Guid cue)
        {
            if (Scene.Mode == DASceneMode.Contextual)
            {
                var context = Scene.Contexts.FirstOrDefault(c => c.Id == cue);
                return context == null ? Task.CompletedTask : EnterContextAsync(context);
            }
            int index = Scene.Steps.FindIndex(s => s.Id == cue);
            return index < 0 ? Task.CompletedTask : GoToStepAsync(index);
        }

        private bool HasCue(Guid id) => Scene.Mode == DASceneMode.Contextual
            ? Scene.Contexts.Any(c => c.Id == id)
            : Scene.Steps.Any(s => s.Id == id);

        /// <summary>
        /// Starts (or restarts) a layer. <paramref name="loopOverride"/> comes from
        /// the command; null keeps the layer's own setting. A layer that does not
        /// loop arms the owning step's auto-advance.
        /// </summary>
        private async Task StartLayerAsync(DASceneLayer layer, double fadeSeconds, double targetVolume,
                                           CancellationToken ct, bool? loopOverride = null, Guid? sceneCueId = null)
        {
            if (layer.IsScene)
            {
                await StartSubSceneAsync(layer, fadeSeconds, targetVolume, ct, sceneCueId);
                return;
            }

            await StopLayerAsync(layer.Id, 0);   // replace any previous instance

            var player = CreatePlayerFor(layer.Audio);
            if (player == null) return;

            if (loopOverride is bool loop) player.Loop = loop;
            if (!player.Loop) ArmStepAdvance(layer.Id, player, ct);

            lock (_lock)
            {
                // StopAsync cancels the session before it takes this lock to collect
                // the players it has to fade out. Registering after that point would
                // leave this layer playing with nothing left to stop it, so the
                // check and the insert must happen under the same lock.
                if (ct.IsCancellationRequested)
                {
                    player.Dispose();
                    return;
                }
                _layerPlayers[layer.Id] = player;
            }
            await player.FadeInAndPlayAsync(Math.Clamp(targetVolume, 0.0, 1.0), fadeSeconds, ct);
        }

        /// <summary>
        /// Whether the layer this command starts will loop: the command's own choice,
        /// falling back to how the layer's audio is configured.
        /// </summary>
        private bool CommandLoops(DASceneCommand command)
        {
            var layer = Scene.Layers.FirstOrDefault(l => l.Id == command.LayerId);
            if (layer?.IsScene == true) return true;   // a sub-scene never reaches an end
            if (command.Loop is bool loop) return loop;
            return layer?.Audio.Loop ?? true;
        }

        /// <summary>
        /// Makes the end of this layer's audio advance the scene, when the step that
        /// started it asks for that. Nothing happens for a step set to manual, and
        /// the trigger is dropped once the scene has moved on: it belongs to the step
        /// that armed it, not to whatever is running when the audio happens to end.
        /// </summary>
        private void ArmStepAdvance(Guid layerId, DAAudioPlayer player, CancellationToken ct)
        {
            int armedEntry = _stepEntry;

            void OnEnded(object? sender, EventArgs e)
            {
                player.PlaybackEnded -= OnEnded;

                if (ct.IsCancellationRequested) return;          // scene stopped/restarted
                if (Scene.Mode != DASceneMode.Linear) return;
                if (!IsPlaying || _stepEntry != armedEntry) return;

                var step = CurrentStep;
                if (step == null) return;

                switch (step.AdvanceMode)
                {
                    case DAStepAdvance.OnLayerEnd:
                        if (step.AdvanceOnLayerEndId != layerId) return;
                        break;

                    case DAStepAdvance.OnAllLayersEnd:
                        // Wait for the last one — i.e. the longest — rather than the first.
                        lock (_lock)
                        {
                            _pendingStepEnds.Remove(layerId);
                            if (_pendingStepEnds.Count > 0) return;
                        }
                        break;

                    default:
                        return;   // manual
                }

                // Hop off the audio backend's callback thread: the next step stops and
                // disposes players, and doing that from inside the callback deadlocks
                // (same reason the looping restart below is posted to the thread pool).
                _ = Task.Run(AdvanceAsync);
            }

            player.PlaybackEnded += OnEnded;
        }

        /// <summary>
        /// Stops every layer that is currently playing, over the given fade. Random
        /// one-shot loops are left alone — they are driven by their own
        /// StartRandom/StopRandom commands, exactly as a single-layer stop leaves them.
        /// </summary>
        private async Task StopAllLayersAsync(double fadeSeconds)
        {
            List<Guid> layerIds;
            lock (_lock) layerIds = _layerPlayers.Keys.Concat(_subScenes.Keys).ToList();

            await Task.WhenAll(layerIds.Select(id => StopLayerAsync(id, fadeSeconds)));
        }

        private async Task StopLayerAsync(Guid layerId, double fadeSeconds)
        {
            DAAudioPlayer? player;
            SubScene? sub = null;
            lock (_lock)
            {
                if (_subScenes.Remove(layerId, out sub)) player = null;
                else if (!_layerPlayers.TryGetValue(layerId, out player)) return;
                else _layerPlayers.Remove(layerId);
            }
            if (sub != null)
            {
                await DisposeSubSceneAsync(sub, fadeSeconds);
                return;
            }
            if (player == null) return;
            await player.FadeOutAndStopAsync((float)fadeSeconds);
            player.Dispose();
        }

        // ── Random one-shot loops (e.g. dog barks, thunder) ──────────────────

        private void StartRandomLoop(DASceneLayer layer, CancellationToken sessionCt)
        {
            StopRandomLoop(layer.Id);

            var cts = CancellationTokenSource.CreateLinkedTokenSource(sessionCt);
            lock (_lock) _randomLoops[layer.Id] = cts;

            _ = Task.Run(async () =>
            {
                var ct = cts.Token;
                try
                {
                    bool first = true;
                    while (!ct.IsCancellationRequested)
                    {
                        if (!(first && layer.FireImmediatelyOnStart))
                        {
                            double min = Math.Max(0.1, layer.RandomMinSeconds);
                            double max = Math.Max(min, layer.RandomMaxSeconds);
                            double wait = min + Random.Shared.NextDouble() * (max - min);
                            await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                        }
                        first = false;

                        PlayOneShot(layer, ct);
                        StateChanged?.Invoke();

                        if (!layer.RandomRepeat) break;
                    }
                }
                catch (TaskCanceledException) { }
            });
        }

        private void StopRandomLoop(Guid layerId)
        {
            lock (_lock)
            {
                if (_randomLoops.TryGetValue(layerId, out var cts))
                {
                    cts.Cancel();
                    _randomLoops.Remove(layerId);
                }
            }
        }

        /// <summary>Plays one overlapping instance of the layer's audio (SFX may stack).</summary>
        private void PlayOneShot(DASceneLayer layer, CancellationToken ct)
        {
            var player = CreatePlayerFor(layer.Audio);
            if (player == null) return;

            // In contextual mode the active context dictates the SFX loudness.
            double volume;
            lock (_lock)
            {
                volume = _sfxVolumeOverride.TryGetValue(layer.Id, out var v)
                    ? v
                    : layer.Audio.Volume;
            }

            player.Loop = false;   // one-shots never loop
            lock (_lock)
            {
                // Same race as StartLayerAsync: a one-shot fired just as the scene
                // stops must not outlive it.
                if (ct.IsCancellationRequested)
                {
                    player.Dispose();
                    return;
                }
                _oneShots.Add(player);
            }

            player.PlaybackEnded += (_, _) =>
            {
                lock (_lock) _oneShots.Remove(player);
                player.Dispose();
            };

            if (layer.Audio.FadeInSeconds > 0)
                _ = player.FadeInAndPlayAsync(volume, layer.Audio.FadeInSeconds);
            else
            {
                player.Volume = volume;
                player.Play();
            }
        }

        private DAAudioPlayer? CreatePlayerFor(DAAudioUsage usage)
        {
            var item = _service.AudioItems.FirstOrDefault(a => a.Id == usage.AudioItemId);
            if (item == null) return null;

            var playablePath = _service.GetPlayablePath(item.LocalFileName);
            if (playablePath == null) return null;

            try { return DAAudioPlayer.Create(playablePath, usage, _audioManager, _bus); }
            catch { return null; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _sessionCts.Cancel();
            lock (_lock)
            {
                foreach (var cts in _randomLoops.Values) cts.Cancel();
                _randomLoops.Clear();
                foreach (var cts in _layerRamps.Values) cts.Cancel();
                _layerRamps.Clear();
                _sfxVolumeOverride.Clear();
                foreach (var p in _layerPlayers.Values) p.Dispose();
                _layerPlayers.Clear();
                foreach (var p in _oneShots) p.Dispose();
                _oneShots.Clear();
                foreach (var sub in _subScenes.Values)
                {
                    sub.Player.StateChanged -= OnSubSceneStateChanged;
                    sub.Player.Dispose();
                    sub.Bus.Detach();
                }
                _subScenes.Clear();
            }
            IsPlaying = false;
        }
    }
}
