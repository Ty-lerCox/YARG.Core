using System;

namespace YARG.Core.Chart.RealGuitar
{
    /// <summary>
    /// Computed Real Guitar runtime transpose plan combining song key shift, Smart Capo Subtraction,
    /// and optional Virtual Standard E Tuning for uniformly detuned songs (e.g. D-Standard).
    /// </summary>
    public readonly struct RealGuitarTransposePlan
    {
        public int SongTranspose { get; }
        public int OriginalCapo { get; }
        public int UniformTuningOffset { get; }
        public bool VirtualStandardTuning { get; }
        public int CapoDrop { get; }
        public int EffectiveCapo { get; }
        public bool SmartCapoSubtraction { get; }

        /// <summary>
        /// Semitones to shift ONLY the monitored guitar speaker audio. The raw electric guitar
        /// goes straight to the pitch detector unshifted (0 ms extra latency).
        /// </summary>
        public int GuitarMonitorShift { get; }

        /// <summary>
        /// Semitones added to the chart's open-string tuning targets for tuning and detection
        /// when <see cref="VirtualStandardTuning"/> keeps a uniformly detuned song in Standard E.
        /// </summary>
        public int DetectorTuningDelta => VirtualStandardTuning ? -UniformTuningOffset : 0;

        public bool HasAnyChange => SongTranspose != 0 || VirtualStandardTuning || CapoDrop != 0 || GuitarMonitorShift != 0;

        public RealGuitarTransposePlan(
            int songTranspose,
            int originalCapo,
            int uniformTuningOffset,
            bool virtualStandardTuning,
            int capoDrop,
            int effectiveCapo,
            int guitarMonitorShift,
            bool smartCapoSubtraction = true)
        {
            SongTranspose = songTranspose;
            OriginalCapo = originalCapo;
            UniformTuningOffset = uniformTuningOffset;
            VirtualStandardTuning = virtualStandardTuning;
            CapoDrop = capoDrop;
            EffectiveCapo = effectiveCapo;
            GuitarMonitorShift = guitarMonitorShift;
            SmartCapoSubtraction = smartCapoSubtraction;
        }

        /// <summary>Short human-readable summary for the pre-song menu and tuner header.</summary>
        public string FormatHint()
        {
            string capoPart = OriginalCapo > 0
                ? (EffectiveCapo == 0 ? "Capo OFF" : $"Capo {EffectiveCapo}")
                : string.Empty;

            string monPart = GuitarMonitorShift != 0
                ? $"Guitar {GuitarMonitorShift:+0;-0} st"
                : string.Empty;

            if (capoPart.Length > 0 && monPart.Length > 0)
                return $"{capoPart}, {monPart}";
            if (capoPart.Length > 0)
                return capoPart;
            if (monPart.Length > 0)
                return monPart;
            return "Direct";
        }

        /// <summary>
        /// Explicit live capo action banner for the Pause HUD &amp; Pre-Song Lobby whenever a Real Guitar
        /// player shifts song key or toggles Smart Capo Auto-Drop vs. Keep Original Capo.
        /// </summary>
        public string FormatCapoStatusBanner()
        {
            string monitorPart = GuitarMonitorShift != 0
                ? $"Monitor {GuitarMonitorShift:+0;-0} st"
                : "Direct Monitor (0 st)";

            if (OriginalCapo > 0)
            {
                if (!SmartCapoSubtraction)
                {
                    return $"KEEP CAPO ON: Fret {OriginalCapo} (Unchanged) · {monitorPart}";
                }

                if (CapoDrop > 0 && EffectiveCapo == 0)
                {
                    return $"SMART CAPO: REMOVE CAPO (Fret {OriginalCapo} -> Open) · {monitorPart}";
                }

                if (CapoDrop > 0)
                {
                    return $"SMART CAPO: MOVE CAPO (Fret {OriginalCapo} -> Fret {EffectiveCapo}) · {monitorPart}";
                }

                return $"SMART CAPO: KEEP CAPO (Fret {OriginalCapo}) · {monitorPart}";
            }

            return $"OPEN NECK (No Capo) · {monitorPart}";
        }
    }

    public static class RealGuitarTranspose
    {
        public const int MIN_SEMITONES = -6;
        public const int MAX_SEMITONES = 6;

        /// <summary>
        /// Returns the common semitone tuning offset if every active string is shifted by the exact
        /// same amount (e.g. D Standard [-2,-2,-2,-2,-2,-2] -> -2, Eb Standard -> -1).
        /// Returns 0 for Standard E or non-uniform tunings such as Drop D ([-2,0,0,0,0,0]).
        /// </summary>
        public static int GetUniformTuningOffset(int[]? tuningOffsets, int stringCount)
        {
            if (tuningOffsets == null || tuningOffsets.Length == 0 || stringCount <= 0)
            {
                return 0;
            }

            int count = Math.Min(stringCount, tuningOffsets.Length);
            int first = tuningOffsets[0];
            if (first == 0)
            {
                return 0;
            }

            for (int i = 1; i < count; i++)
            {
                if (tuningOffsets[i] != first)
                {
                    return 0;
                }
            }

            return first;
        }

        /// <summary>
        /// Computes Smart Capo Subtraction + Virtual Standard E Tuning + GuitarMonitor pitch shift.
        /// When <paramref name="smartCapoSubtraction"/> is true and transposing downward on a capoed
        /// arrangement, lowers the physical capo first before applying any remaining digital pitch shift
        /// to the monitored guitar audio. When false ("Keep Original Capo"), keeps <c>EffectiveCapo == OriginalCapo</c>
        /// and shifts the full <c>SongTranspose</c> on <c>GuitarMonitorShift</c>.
        /// </summary>
        public static RealGuitarTransposePlan Compute(
            int originalCapo,
            int uniformTuningOffset,
            int songTranspose,
            bool keepStandardTuning = true,
            bool smartCapoSubtraction = true)
        {
            int clampedSong = Math.Clamp(songTranspose, MIN_SEMITONES, MAX_SEMITONES);
            int clampedCapo = Math.Max(0, originalCapo);
            bool virtualStd = keepStandardTuning && uniformTuningOffset != 0;
            int virtualTuning = virtualStd ? uniformTuningOffset : 0;

            int totalShift = virtualTuning + clampedSong;
            int capoDrop = (smartCapoSubtraction && clampedCapo > 0 && totalShift < 0)
                ? Math.Min(clampedCapo, -totalShift)
                : 0;
            int effectiveCapo = clampedCapo - capoDrop;
            int guitarMonitorShift = totalShift + capoDrop;

            return new RealGuitarTransposePlan(
                songTranspose: clampedSong,
                originalCapo: clampedCapo,
                uniformTuningOffset: uniformTuningOffset,
                virtualStandardTuning: virtualStd,
                capoDrop: capoDrop,
                effectiveCapo: effectiveCapo,
                guitarMonitorShift: guitarMonitorShift,
                smartCapoSubtraction: smartCapoSubtraction);
        }

        public static RealGuitarTransposePlan ComputeForArrangement(
            RealGuitarArrangement? arrangement,
            int songTranspose,
            bool keepStandardTuning = true,
            bool smartCapoSubtraction = true)
        {
            if (arrangement == null)
            {
                return Compute(0, 0, songTranspose, keepStandardTuning, smartCapoSubtraction);
            }

            int uniformOffset = GetUniformTuningOffset(arrangement.TuningOffsets, arrangement.StringCount);
            return Compute(arrangement.Capo, uniformOffset, songTranspose, keepStandardTuning, smartCapoSubtraction);
        }
    }
}
