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
    /// A shared output gain for a group of <see cref="DAAudioPlayer"/>s — the
    /// master fader of one <see cref="DAScenarioPlayer"/>.
    ///
    /// Players multiply their own <see cref="DAAudioPlayer.Volume"/> (which fades,
    /// crossfades and per-usage levels keep driving) by <see cref="Gain"/>, so the
    /// bus can be moved at any time without disturbing anything in flight. Players
    /// attach themselves to the bus and re-apply their volume on
    /// <see cref="GainChanged"/>.
    /// </summary>
    public sealed class DAAudioBus
    {
        private double _volume = 1.0;
        private bool _isMuted;

        /// <summary>
        /// The bus this one feeds into, or null for a scenario's master fader. A
        /// scene played as a layer of another scene gets a bus of its own under the
        /// parent's, so the parent can fade the whole sub-scene while the
        /// scenario's fader and mute still apply to it.
        /// </summary>
        private DAAudioBus? _parent;

        public DAAudioBus() { }

        public DAAudioBus(DAAudioBus? parent)
        {
            _parent = parent;
            if (_parent != null) _parent.GainChanged += OnParentGainChanged;
        }

        private void OnParentGainChanged() => GainChanged?.Invoke();

        /// <summary>Stops following the parent bus, so a discarded sub-scene bus can be collected.</summary>
        public void Detach()
        {
            if (_parent != null) _parent.GainChanged -= OnParentGainChanged;
            _parent = null;
        }

        /// <summary>
        /// Moves <see cref="Volume"/> to <paramref name="target"/> over
        /// <paramref name="seconds"/>, in small steps. Cancelling leaves the volume
        /// where the ramp had brought it.
        /// </summary>
        public async Task RampVolumeAsync(double target, double seconds, CancellationToken ct = default)
        {
            target = Math.Clamp(target, 0.0, 1.0);
            if (seconds <= 0)
            {
                Volume = target;
                return;
            }

            const int stepMs = 50;
            double start = _volume;
            int steps = Math.Max(1, (int)(seconds * 1000 / stepMs));
            try
            {
                for (int i = 1; i <= steps; i++)
                {
                    await Task.Delay(stepMs, ct);
                    Volume = start + (target - start) * i / steps;
                }
            }
            catch (TaskCanceledException)
            {
                // Superseded by another ramp, or the scene stopped: the volume stays put.
            }
        }

        /// <summary>Master level 0..1 (independent of the mute flag).</summary>
        public double Volume
        {
            get => _volume;
            set
            {
                double v = Math.Clamp(value, 0.0, 1.0);
                if (Math.Abs(v - _volume) < 0.0001) return;
                _volume = v;
                GainChanged?.Invoke();
            }
        }

        /// <summary>Silences the bus while remembering <see cref="Volume"/>.</summary>
        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                if (_isMuted == value) return;
                _isMuted = value;
                GainChanged?.Invoke();
            }
        }

        /// <summary>Multiplier actually applied by the players.</summary>
        public double Gain => (_isMuted ? 0.0 : _volume) * (_parent?.Gain ?? 1.0);

        /// <summary>Raised whenever <see cref="Gain"/> changes.</summary>
        public event Action? GainChanged;
    }
}
