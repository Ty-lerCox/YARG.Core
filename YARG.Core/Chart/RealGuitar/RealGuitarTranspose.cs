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
            bool smartCapoSubtraction = false)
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
        /// Explicit live capo &amp; digital shift banner for the Pause HUD &amp; Pre-Song Lobby:
        /// - Default (<c>SmartCapoSubtraction == false</c>, Pure Digital Transpose / Keep Original Capo):
        ///   <c>CAPO FRET 4 · DIGITAL SHIFT -6 ST</c>
        /// - Opt-in (<c>SmartCapoSubtraction == true</c>, Smart Capo Auto-Drop):
        ///   <c>SMART CAPO: REMOVE CAPO -&gt; OPEN · MONITOR -2 ST</c>
        /// </summary>
        public string FormatCapoStatusBanner()
        {
            if (!SmartCapoSubtraction)
            {
                string digitalPart = GuitarMonitorShift != 0
                    ? $"DIGITAL SHIFT {GuitarMonitorShift:+0;-0} ST"
                    : "DIRECT (0 ST)";

                return OriginalCapo > 0
                    ? $"CAPO FRET {OriginalCapo} · {digitalPart}"
                    : $"OPEN NECK · {digitalPart}";
            }

            string monitorPart = GuitarMonitorShift != 0
                ? $"MONITOR {GuitarMonitorShift:+0;-0} ST"
                : "DIRECT MONITOR (0 ST)";

            if (OriginalCapo > 0)
            {
                if (CapoDrop > 0 && EffectiveCapo == 0)
                {
                    return $"SMART CAPO: REMOVE CAPO -> OPEN · {monitorPart}";
                }

                if (CapoDrop > 0)
                {
                    return $"SMART CAPO: MOVE CAPO (Fret {OriginalCapo} -> Fret {EffectiveCapo}) · {monitorPart}";
                }

                return $"SMART CAPO: KEEP CAPO FRET {OriginalCapo} · {monitorPart}";
            }

            return $"OPEN NECK · {monitorPart}";
        }

        /// <summary>
        /// Locked plain-English mode name for FretShift UI badges and switches:
        /// - Default (<c>SmartCapoSubtraction == false</c>): <c>Keep Capo on Fret N (Drop Pedal)</c> (or <c>Keep Neck Open (Drop Pedal)</c>)
        /// - Opt-in (<c>SmartCapoSubtraction == true</c>): <c>Move Physical Capo</c>
        /// </summary>
        public string FormatModeLabel()
        {
            if (!SmartCapoSubtraction)
            {
                return OriginalCapo > 0
                    ? $"Keep Capo on Fret {OriginalCapo} (Drop Pedal)"
                    : "Keep Neck Open (Drop Pedal)";
            }

            return "Move Physical Capo";
        }

        /// <summary>
        /// Plain-English physical guitar instruction telling the player exactly where their physical capo clamp goes.
        /// </summary>
        public string FormatPhysicalCapoAction()
        {
            if (!SmartCapoSubtraction)
            {
                if (OriginalCapo > 0)
                {
                    return SongTranspose != 0
                        ? $"Keep Capo on Fret {OriginalCapo}"
                        : $"Clamp Capo on Fret {OriginalCapo}";
                }

                return "Open Neck (No Capo)";
            }

            if (OriginalCapo > 0)
            {
                if (CapoDrop > 0 && EffectiveCapo == 0)
                {
                    return $"Take Capo OFF (Was Fret {OriginalCapo})";
                }

                if (CapoDrop > 0)
                {
                    return $"Slide Capo to Fret {EffectiveCapo} (Was Fret {OriginalCapo})";
                }

                return $"Keep Capo on Fret {OriginalCapo}";
            }

            return "Open Neck (No Capo)";
        }

        /// <summary>
        /// Plain-English headphone / drop-pedal audio monitoring summary (replaces raw DSP 'Monitor -N st' jargon).
        /// </summary>
        public string FormatDropPedalSummary()
        {
            return GuitarMonitorShift != 0
                ? $"Drop Pedal {GuitarMonitorShift:+0;-0} st"
                : "Natural Tone (0 st)";
        }

        /// <summary>
        /// Explicit badge text when <see cref="VirtualStandardTuning"/> keeps a uniformly detuned song (e.g. Eb/D-Std)
        /// in Standard E and shifts monitoring digitally instead. Empty when not active.
        /// </summary>
        public string FormatVirtualTuningBadge()
        {
            return VirtualStandardTuning && UniformTuningOffset != 0
                ? $"Stay in Standard E (Drop Pedal {UniformTuningOffset:+0;-0} st)"
                : string.Empty;
        }

        /// <summary>
        /// Single-line plain-English status summary combining physical capo placement and drop-pedal shift.
        /// Never contains em dashes.
        /// </summary>
        public string FormatPlainEnglishBanner()
        {
            string physical = FormatPhysicalCapoAction();
            string pedal = FormatDropPedalSummary();
            if (SmartCapoSubtraction && OriginalCapo > 0)
            {
                return $"Move Physical Capo: {physical} \u00B7 {pedal}";
            }

            if (!SmartCapoSubtraction && OriginalCapo > 0 && GuitarMonitorShift != 0)
            {
                return $"Keep Capo on Fret {OriginalCapo} (Drop Pedal {GuitarMonitorShift:+0;-0} st)";
            }

            return $"{physical} \u00B7 {pedal}";
        }
    }

    public static class RealGuitarTranspose
    {
        public const int MIN_SEMITONES = -6;
        public const int MAX_SEMITONES = 6;

        /// <summary>Maximum allowed 1-click Auto-Trim Capo Pitch compensation in cents (+/-30c).</summary>
        public const double MAX_CAPO_TRIM_CENTS = 30.0;

        /// <summary>Step 2 post-capo 6-string strum check upper clean threshold (+20c) before holding with coaching.</summary>
        public const double STRUM_CHECK_HOLD_SHARP_CENTS = 20.0;

        /// <summary>Step 2 post-capo 6-string strum check lower clean threshold (-15c) before holding with coaching.</summary>
        public const double STRUM_CHECK_HOLD_FLAT_CENTS = -15.0;

        /// <summary>In-song rolling pitch drift threshold (+/-18c) for proactive highway coaching when misses occur.</summary>
        public const double PITCH_HEALTH_WARN_CENTS = 18.0;

        /// <summary>Clamps a measured capo pitch trim offset safely within [-30, +30] cents.</summary>
        public static double ClampCapoTrimCents(double cents)
        {
            if (!double.IsFinite(cents))
            {
                return 0.0;
            }

            return Math.Clamp(cents, -MAX_CAPO_TRIM_CENTS, MAX_CAPO_TRIM_CENTS);
        }

        /// <summary>
        /// Computes the exact expected sounding MIDI pitch for a string and highway fret, incorporating
        /// virtual standard tuning delta, effective capo for open strings, chart cent offset, and optional
        /// session Capo Pitch Trim (active only when <paramref name="effectiveCapo"/> &gt; 0, capped at +/-30c).
        /// </summary>
        public static double ComputeExpectedNoteMidi(
            int openStringMidi,
            int detectorTuningDelta,
            int effectiveCapo,
            int highwayFret,
            double arrangementCentOffset,
            double capoTrimCents = 0.0)
        {
            int clampedCapo = Math.Max(0, effectiveCapo);
            int physicalFret = highwayFret <= 0 ? clampedCapo : highwayFret;
            double activeTrim = clampedCapo > 0 ? ClampCapoTrimCents(capoTrimCents) : 0.0;
            return openStringMidi + detectorTuningDelta + physicalFret + (arrangementCentOffset + activeTrim) / 100.0;
        }

        /// <summary>
        /// Formats the primary fret number displayed on the 3D highway / notes when a capo is active:
        /// - Default (<paramref name="capoRelativePrimary"/> = <c>false</c>): physical neck fret (<c>5, 6, 7</c>).
        /// - Opt-in (<paramref name="capoRelativePrimary"/> = <c>true</c>): capo-relative fret (<c>1, 2, 3</c>).
        /// </summary>
        public static string FormatPrimaryFretLabel(int physicalFret, int effectiveCapo, bool capoRelativePrimary)
        {
            if (physicalFret <= 0)
            {
                return "0";
            }

            if (capoRelativePrimary && effectiveCapo > 0 && physicalFret > effectiveCapo)
            {
                return (physicalFret - effectiveCapo).ToString();
            }

            return physicalFret.ToString();
        }

        /// <summary>
        /// Formats the secondary hint label displayed beside visible frets past an active capo:
        /// - Default (<paramref name="capoRelativePrimary"/> = <c>false</c>): <c>(+1), (+2), (+3)</c>.
        /// - Opt-in (<paramref name="capoRelativePrimary"/> = <c>true</c>): physical fret hint <c>(5), (6), (7)</c>.
        /// </summary>
        public static string FormatSecondaryFretHint(int physicalFret, int effectiveCapo, bool capoRelativePrimary)
        {
            if (effectiveCapo <= 0 || physicalFret <= effectiveCapo)
            {
                return string.Empty;
            }

            return capoRelativePrimary
                ? $"({physicalFret})"
                : $"(+{physicalFret - effectiveCapo})";
        }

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
        /// Computes Real Guitar runtime transpose plan:
        /// - Default (<paramref name="smartCapoSubtraction"/> = <c>false</c>, Keep Original Capo / Pure Digital Transpose):
        ///   never asks the guitarist to move or remove their capo (<c>EffectiveCapo = OriginalCapo</c>, <c>CapoDrop = 0</c>)
        ///   and shifts the full <c>SongTranspose</c> on <c>GuitarMonitorShift</c> like a drop pedal.
        /// - Opt-in (<paramref name="smartCapoSubtraction"/> = <c>true</c>, Smart Capo Auto-Drop):
        ///   lowers or removes the physical capo first on negative shifts before shifting <c>GuitarMonitorShift</c>.
        /// </summary>
        public static RealGuitarTransposePlan Compute(
            int originalCapo,
            int uniformTuningOffset,
            int songTranspose,
            bool keepStandardTuning = true,
            bool smartCapoSubtraction = false)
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
            bool smartCapoSubtraction = false)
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
