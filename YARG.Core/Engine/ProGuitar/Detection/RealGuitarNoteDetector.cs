using System;
using System.Threading;
using System.Collections.Generic;
using YARG.Core.Logging;

namespace YARG.Core.Engine.ProGuitar.Detection
{
    /// <summary>A note the chart expects next, with the pitch it should sound at.</summary>
    public readonly struct ExpectedNote
    {
        public readonly int String;
        public readonly int Fret;
        /// <summary>Sounding pitch as a (fractional) MIDI note: tuning, capo and cent offset applied.</summary>
        public readonly double Midi;

        public ExpectedNote(int stringIndex, int fret, double midi)
        {
            String = stringIndex;
            Fret = fret;
            Midi = midi;
        }
    }

    /// <summary>A chart note or chord the detector listens for.</summary>
    public sealed class ExpectedChord
    {
        /// <summary>Identifies the chord across updates (for example the chart note's index).</summary>
        public int Id;
        /// <summary>When it should be played, in the detector's time base (seconds).</summary>
        public double Time;
        /// <summary>When its longest sustain ends (equal to <see cref="Time"/> if it doesn't sustain).</summary>
        public double EndTime;
        /// <summary>Hammer-ons, pull-offs and taps sound without a pick attack.</summary>
        public bool NeedsNoAttack;
        public ExpectedNote[] Notes = Array.Empty<ExpectedNote>();
    }

    /// <summary>What the detector heard, as guitar controller input.</summary>
    public readonly struct DetectorOutput
    {
        public enum Kind : byte
        {
            /// <summary>Hold <see cref="Fret"/> on <see cref="String"/> (-1 releases it).</summary>
            Fret,
            /// <summary>Strike <see cref="String"/>.</summary>
            Strike,
        }

        public readonly double Time;
        public readonly Kind Type;
        public readonly int String;
        public readonly int Fret;
        /// <summary>The chord this belongs to (-1 for releases).</summary>
        public readonly int ChordId;

        public DetectorOutput(double time, Kind type, int stringIndex, int fret, int chordId)
        {
            Time = time;
            Type = type;
            String = stringIndex;
            Fret = fret;
            ChordId = chordId;
        }

        public override string ToString() => $"{Time:0.000} {Type} s{String} f{Fret} (chord {ChordId})";
    }

    /// <summary>
    /// Summary of a Step 2 post-capo 6-string strum / brush intonation check across all active strings.
    /// </summary>
    public readonly struct CapoStrumEvaluation
    {
        public readonly int TargetCount;
        public readonly int MeasuredCount;
        public readonly bool AllStringsHeard;
        public readonly bool StrumQuorumReached;
        public readonly bool NeedsAttention;
        public readonly int WorstStringIndex;
        public readonly double WorstCents;
        public readonly double AverageCents;
        public readonly double RecommendedTrimCents;

        public CapoStrumEvaluation(
            int targetCount,
            int measuredCount,
            bool allStringsHeard,
            bool strumQuorumReached,
            bool needsAttention,
            int worstStringIndex,
            double worstCents,
            double averageCents,
            double recommendedTrimCents)
        {
            TargetCount = targetCount;
            MeasuredCount = measuredCount;
            AllStringsHeard = allStringsHeard;
            StrumQuorumReached = strumQuorumReached;
            NeedsAttention = needsAttention;
            WorstStringIndex = worstStringIndex;
            WorstCents = worstCents;
            AverageCents = averageCents;
            RecommendedTrimCents = recommendedTrimCents;
        }
    }

    /// <summary>
    /// Listens to a real guitar or bass and decides, chord by chord, whether the notes the chart expects were
    /// played. Based on the approach of feedBack's note detection plugin (MIT licensed,
    /// github.com/got-feedback/feedBack-plugin-notedetect): single notes are checked by pitch (YIN), chords by
    /// how much of the sound's energy sits at each expected string's pitch and harmonics, and a note only counts
    /// if it was picked (an onset) unless it is a hammer-on, pull-off or tap.
    /// </summary>
    /// <remarks>
    /// Feed it mono samples with <see cref="Process"/>; it reports what was heard as fret and strike inputs
    /// timed at the pick attack, which the pro guitar engine then scores like a controller. Not thread safe:
    /// call everything from one thread, except <see cref="SetExpected"/>, which may be called from another.
    /// </remarks>
    public sealed class RealGuitarNoteDetector
    {
        // Analysis sizes: a 4096-sample window resolves low bass (low E is ~24 ms a period, and chords need the
        // frequency resolution); the analysis runs every hop.
        private const int WINDOW = 4096;
        private const int PITCH_WINDOW = 2048;
        private const int HOP = 256;

        private const double MIN_FREQUENCY = 35;   // below a 5-string bass's low B (~31 Hz) is noise
        private const double MAX_FREQUENCY = 1400; // above the 24th fret of high E

        /// <summary>Fraction of a chord's strings that must be heard ringing for the chord to count.</summary>
        public double ChordLeniency = 0.75;
        /// <summary>How far off pitch (in semitones) a single note may be and still count.</summary>
        public double PitchTolerance = 0.5;
        /// <summary>Seconds before a chart note that playing it still counts.</summary>
        public double EarlyWindow = 0.2;
        /// <summary>Seconds after a chart note that playing it still counts.</summary>
        public double LateWindow = 0.25;
        /// <summary>Level (dBFS) below which the input is treated as silence.</summary>
        public double NoiseGateDb = -55;
        /// <summary>Rise in level (dB) over the recent minimum that counts as a pick attack.</summary>
        public double OnsetRiseDb = 4.5;
        /// <summary>A string's share of the sound's energy above which it counts as ringing.</summary>
        public double StringEnergyShare = 0.03;
        /// <summary>
        /// Share of the sound's energy that must sit at the chord's notes and their harmonics. Other notes ringing
        /// louder than this (a chord played in the wrong place, open strings strummed) mean the wrong chord.
        /// </summary>
        public double ChordPurity = 0.87;
        /// <summary>How long a strum takes to cross the strings (seconds): chords are judged once it has.</summary>
        public double StrumTime = 0.045;
        /// <summary>How long after a pick attack (seconds) the notes may be recognised.</summary>
        public double MatchAfterAttack = 0.17;
        /// <summary>A sustained note is released after its pitch has been gone this long (seconds).</summary>
        public double ReleaseAfter = 0.3;

        public readonly int SampleRate;

        // Audio history
        private readonly float[] _ring = new float[WINDOW];
        private int _ringPosition;
        private long _samplesSeen;
        private int _sinceHop;

        // Analysis buffers
        private readonly float[] _window = new float[WINDOW];
        private readonly float[] _hann = new float[WINDOW];
        private readonly float[] _real = new float[WINDOW];
        private readonly float[] _imag = new float[WINDOW];
        private readonly float[] _power = new float[WINDOW / 2];
        private readonly float[] _yin = new float[WINDOW / 2];
        private bool _spectrumValid;
        private long _hopCount;

        // Onsets
        private readonly Queue<(double Time, double Db)> _levels = new();
        private double _lastOnsetTime = double.NegativeInfinity;
        private double _lastOnsetUsed = double.NegativeInfinity;
        private double _previousHopDb = -120;

        // Chart
        private volatile ExpectedChord[] _expected = Array.Empty<ExpectedChord>();
        private readonly HashSet<int> _resolved = new();

        // Why chords were missed, for the log: the best try at each chord while it could still be hit
        private readonly Dictionary<int, (int Ringing, int Needed, bool Attack, string Missing)> _chordTries = new();
        private readonly HashSet<int> _missReported = new();
        private int _missLogs;
        private const int MAX_MISS_LOGS = 60;
        private int _lastRinging;
        private string _lastMissing = string.Empty;
        private readonly Dictionary<int, double> _bestPurity = new();
        private readonly Dictionary<int, (double Attack, int Mask)> _heardSincePick = new();
        private readonly List<double> _hitPurities = new();

        // Sustains being held: string → (fret, midi, end time, last time heard)
        private readonly Dictionary<int, (int Fret, double Midi, double End, double LastHeard)> _held = new();

        /// <summary>
        /// Sentinel value (<c>0.0</c>) for <see cref="TunerTarget"/> enabling full-range chromatic pitch detection
        /// (used in the Capo Lab and Pause Live Mini-Tuner when no single string target is locked).
        /// </summary>
        public const double CHROMATIC_TUNER_TARGET = 0.0;

        /// <summary>The level (dBFS) of the most recent hop, for an input meter.</summary>
        public double CurrentLevelDb { get; private set; } = -120;

        /// <summary>The pitch (MIDI) heard in the most recent analysis, or NaN.</summary>
        public double CurrentMidi { get; private set; } = double.NaN;

        // Tuner: while a target is set, the pitch near it is measured every few hops
        private double _tunerTarget = double.NaN;
        private int _tunerHop;

        /// <summary>
        /// The string the tuner is listening for (MIDI, fractional), <see cref="CHROMATIC_TUNER_TARGET"/> for
        /// full-neck chromatic pitch detection, or NaN when not tuning.
        /// </summary>
        public double TunerTarget
        {
            get => Interlocked.CompareExchange(ref _tunerTarget, 0, 0);
            set => Interlocked.Exchange(ref _tunerTarget, value);
        }

        private double _tunerMidi = double.NaN;
        private double _tunerRawMidi = double.NaN;

        /// <summary>The pitch (MIDI, fractional) heard near <see cref="TunerTarget"/>, or NaN if none.</summary>
        public double TunerMidi
        {
            get => Interlocked.CompareExchange(ref _tunerMidi, 0, 0);
            private set => Interlocked.Exchange(ref _tunerMidi, value);
        }

        /// <summary>
        /// Unfolded raw YIN pitch (MIDI, fractional) before +/-12 octave folding, used to detect when a player
        /// accidentally left a capo clamped on Fret 1..7 during Step 1 open-string tuning.
        /// </summary>
        public double TunerRawMidi
        {
            get => Interlocked.CompareExchange(ref _tunerRawMidi, 0, 0);
            private set => Interlocked.Exchange(ref _tunerRawMidi, value);
        }

        // Step 2 Post-Capo 6-String Strum / Brush Intonation Check (zero per-hop heap allocations)
        private readonly object _capoCheckLock = new();
        private readonly double[] _capoTargets = new double[6];
        private readonly double[] _capoMeasuredCents = { double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN };
        private int _capoTargetCount;
        private volatile bool _capoCheckActive;

        // In-song rolling intonation / pitch health tracker (persists across Pause so Pause HUD can display it)
        private readonly object _intonationLock = new();
        private readonly double[] _stringCentsBias = { double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN };
        private double _rollingCentsBias;
        private volatile int _rollingPitchSampleCount;
        private volatile int _recentIntonationMissCount;
        private double _lastChordPeakCentsOffset = double.NaN;

        /// <summary>Exponential moving average of signed pitch deviation in cents during gameplay.</summary>
        public double RollingCentsBias => Interlocked.CompareExchange(ref _rollingCentsBias, 0, 0);

        /// <summary>Number of pitched notes/chords contributing to <see cref="RollingCentsBias"/>.</summary>
        public int RollingPitchSampleCount => _rollingPitchSampleCount;

        /// <summary>Recent chord misses where spectral peaks sat sharp/flat near the +/-35c chord purity wall.</summary>
        public int RecentIntonationMissCount => _recentIntonationMissCount;

        /// <summary>Configures Step 2 post-capo 6-string strum/brush target pitches (openMidi + effectiveCapo).</summary>
        public void SetCapoStrumTargets(ReadOnlySpan<double> targets)
        {
            lock (_capoCheckLock)
            {
                int count = Math.Min(targets.Length, _capoTargets.Length);
                _capoTargetCount = count;
                for (int i = 0; i < count; i++)
                {
                    _capoTargets[i] = targets[i];
                    _capoMeasuredCents[i] = double.NaN;
                }
                for (int i = count; i < _capoMeasuredCents.Length; i++)
                {
                    _capoMeasuredCents[i] = double.NaN;
                }
                _capoCheckActive = count > 0;
            }
        }

        /// <summary>Stops Step 2 post-capo strum measurement.</summary>
        public void ClearCapoStrumTargets()
        {
            lock (_capoCheckLock)
            {
                _capoCheckActive = false;
                _capoTargetCount = 0;
                for (int i = 0; i < _capoMeasuredCents.Length; i++)
                {
                    _capoMeasuredCents[i] = double.NaN;
                }
            }
        }

        /// <summary>Copies current Step 2 per-string cent offsets into <paramref name="destination"/> and returns target count.</summary>
        public int CopyCapoStrumCents(Span<double> destination)
        {
            lock (_capoCheckLock)
            {
                int count = Math.Min(_capoTargetCount, destination.Length);
                for (int i = 0; i < count; i++)
                {
                    destination[i] = _capoMeasuredCents[i];
                }
                return count;
            }
        }

        /// <summary>Copies rolling per-string gameplay cent biases into <paramref name="destination"/>.</summary>
        public void CopyPerStringCentsBias(Span<double> destination)
        {
            lock (_intonationLock)
            {
                int count = Math.Min(_stringCentsBias.Length, destination.Length);
                for (int i = 0; i < count; i++)
                {
                    destination[i] = _stringCentsBias[i];
                }
            }
        }

        /// <summary>Clears rolling gameplay intonation drift (for example right after applying Auto-Trim Capo Pitch).</summary>
        public void ResetIntonationHealth()
        {
            lock (_intonationLock)
            {
                Interlocked.Exchange(ref _rollingCentsBias, 0.0);
                _rollingPitchSampleCount = 0;
                _recentIntonationMissCount = 0;
                for (int i = 0; i < _stringCentsBias.Length; i++)
                {
                    _stringCentsBias[i] = double.NaN;
                }
            }
        }

        /// <summary>
        /// Detects whether a raw YIN pitch heard during Step 1 open-string tuning looks like a physical capo
        /// accidentally left clamped on Frets 1..7 (within +/-42 cents of an integer semitone step above open target).
        /// Returns the suspected capo fret (1..7), or 0 if none.
        /// </summary>
        public static int DetectSuspectedCapoFret(double openTargetMidi, double rawHeardMidi)
        {
            if (!double.IsFinite(openTargetMidi) || !double.IsFinite(rawHeardMidi))
            {
                return 0;
            }

            double diff = rawHeardMidi - openTargetMidi;
            int nearestFret = (int) Math.Round(diff);
            if (nearestFret >= 1 && nearestFret <= 7 && Math.Abs(diff - nearestFret) <= 0.42)
            {
                return nearestFret;
            }

            return 0;
        }

        /// <summary>
        /// Evaluates Step 2 post-capo string cent measurements against the locked FretShift thresholds
        /// (clean window [-15c, +20c], recommended 1-click Auto-Trim capped at +/-30c).
        /// </summary>
        public static CapoStrumEvaluation EvaluateCapoIntonation(
            ReadOnlySpan<double> measuredCents,
            double sharpHoldCents = 20.0,
            double flatHoldCents = -15.0,
            double maxTrimCents = 30.0)
        {
            int targetCount = measuredCents.Length;
            if (targetCount <= 0)
            {
                return default;
            }

            Span<double> valid = stackalloc double[Math.Min(12, targetCount)];
            int measured = 0;
            bool needsAttention = false;
            int worstIdx = -1;
            double worstCents = 0.0;
            double sum = 0.0;

            for (int i = 0; i < targetCount && i < valid.Length; i++)
            {
                double c = measuredCents[i];
                if (!double.IsFinite(c))
                {
                    continue;
                }

                valid[measured++] = c;
                sum += c;
                if (c > sharpHoldCents || c < flatHoldCents)
                {
                    needsAttention = true;
                }

                if (worstIdx < 0 || Math.Abs(c) > Math.Abs(worstCents))
                {
                    worstIdx = i;
                    worstCents = c;
                }
            }

            if (measured == 0)
            {
                return new CapoStrumEvaluation(targetCount, 0, false, false, false, -1, 0.0, 0.0, 0.0);
            }

            // Insertion-sort valid slice for exact median trim recommendation (robust against a single unpicked string)
            for (int i = 1; i < measured; i++)
            {
                double key = valid[i];
                int j = i - 1;
                while (j >= 0 && valid[j] > key)
                {
                    valid[j + 1] = valid[j];
                    j--;
                }
                valid[j + 1] = key;
            }

            double median = (measured & 1) == 1
                ? valid[measured / 2]
                : 0.5 * (valid[measured / 2 - 1] + valid[measured / 2]);
            double avg = sum / measured;
            double recommendedTrim = Math.Clamp(Math.Round(median), -maxTrimCents, maxTrimCents);
            int quorumNeeded = targetCount >= 6 ? 5 : targetCount;

            return new CapoStrumEvaluation(
                targetCount: targetCount,
                measuredCount: measured,
                allStringsHeard: measured >= targetCount,
                strumQuorumReached: measured >= quorumNeeded,
                needsAttention: needsAttention,
                worstStringIndex: worstIdx,
                worstCents: worstCents,
                averageCents: avg,
                recommendedTrimCents: recommendedTrim);
        }

        public RealGuitarNoteDetector(int sampleRate)
        {
            SampleRate = sampleRate;
            for (int i = 0; i < WINDOW; i++)
                _hann[i] = (float) (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (WINDOW - 1)));
        }

        /// <summary>Replaces the chords listened for (the next few seconds of the chart). Thread safe.</summary>
        public void SetExpected(ExpectedChord[] chords) => _expected = chords;

        /// <summary>Forgets everything heard (after a seek, restart or pause).</summary>
        public void Reset()
        {
            Array.Clear(_ring, 0, _ring.Length);
            _ringPosition = 0;
            _samplesSeen = 0;
            _sinceHop = 0;
            _levels.Clear();
            _lastOnsetTime = double.NegativeInfinity;
            _lastOnsetUsed = double.NegativeInfinity;
            _previousHopDb = -120;
            _resolved.Clear();
            _held.Clear();
            _chordTries.Clear();
            _heardSincePick.Clear();
            _bestPurity.Clear();
        }

        /// <summary>
        /// Adds samples that end at <paramref name="endTime"/> (in the same time base as the expected chords) and
        /// appends anything heard to <paramref name="outputs"/>.
        /// </summary>
        public void Process(ReadOnlySpan<float> samples, double endTime, List<DetectorOutput> outputs)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                _ring[_ringPosition] = samples[i];
                _ringPosition = (_ringPosition + 1) % WINDOW;
                _samplesSeen++;

                if (++_sinceHop >= HOP)
                {
                    _sinceHop = 0;
                    double hopEnd = endTime - (samples.Length - 1 - i) / (double) SampleRate;
                    Analyze(hopEnd, outputs);
                }
            }
        }

        // ------------------------------------------------------------------------------------------------

        private void Analyze(double time, List<DetectorOutput> outputs)
        {
            _spectrumValid = false;
            CopyWindow();

            // Level and pick attacks, from the newest hop
            double db = LevelDb(WINDOW - HOP, HOP);
            CurrentLevelDb = db;
            DetectOnset(time, db);

            UpdateHeldNotes(time, db, outputs);

            if (_samplesSeen < PITCH_WINDOW || db < NoiseGateDb)
            {
                CurrentMidi = double.NaN;
                TunerMidi = double.NaN;
                TunerRawMidi = double.NaN;
                return;
            }

            double tunerTarget = TunerTarget;
            if (!double.IsNaN(tunerTarget) && (++_tunerHop & 3) == 0)
            {
                if (tunerTarget == CHROMATIC_TUNER_TARGET)
                {
                    double chrom = DetectChromaticPitch();
                    TunerRawMidi = chrom;
                    TunerMidi = chrom;
                }
                else
                {
                    // Preserve raw unfolded pitch for Capo-Left-On detection, then fold > 6 st octave slips
                    double midi = DetectPitch(tunerTarget);
                    TunerRawMidi = midi;
                    if (!double.IsNaN(midi))
                    {
                        while (midi - tunerTarget > 6) midi -= 12;
                        while (tunerTarget - midi > 6) midi += 12;
                    }
                    TunerMidi = midi;
                }
            }

            if (_capoCheckActive && (_hopCount & 1) == 0)
            {
                AnalyzeCapoStrumCheck();
            }

            // The analysis window is centred about half a pitch window before now
            double analysisTime = time - PITCH_WINDOW / 2.0 / SampleRate;

            // Checking chords every other hop (~10 ms at 48 kHz) is plenty and halves the cost
            if ((++_hopCount & 1) != 0)
                return;

            var chords = _expected;
            foreach (var chord in chords)
            {
                if (_resolved.Contains(chord.Id) || chord.Notes.Length == 0)
                    continue;
                if (analysisTime < chord.Time - EarlyWindow - PITCH_WINDOW / (double) SampleRate)
                    break; // the rest are later still
                if (analysisTime > chord.Time + LateWindow + PITCH_WINDOW / (double) SampleRate)
                {
                    ReportMiss(chord);
                    continue; // too late for this one
                }

                // Picked notes need a fresh attack near the chart time
                double attack = _lastOnsetTime;
                if (!chord.NeedsNoAttack)
                {
                    // Judged in the moments after the pick: as a strum rings out the high strings fade first, and
                    // what's left (often open low strings) can fit a different chord
                    if (attack <= _lastOnsetUsed || attack < chord.Time - EarlyWindow || attack > chord.Time + LateWindow ||
                        time - attack > MatchAfterAttack)
                    {
                        if (chord.Notes.Length > 1 && !_chordTries.ContainsKey(chord.Id))
                            _chordTries[chord.Id] = (0, chord.Notes.Length, false, "");
                        continue;
                    }
                }

                // Chords: the strings heard since the pick count, but the chord is only judged once the whole strum
                // has arrived (the first strings alone can fit another chord)
                bool strumming = !chord.NeedsNoAttack && chord.Notes.Length > 1 && time - attack < StrumTime;
                if (!Matches(chord, chord.NeedsNoAttack ? double.NaN : attack, strumming))
                {
                    if (strumming)
                        continue;
                    if (chord.Notes.Length > 1)
                    {
                        int needed = (int) Math.Ceiling(chord.Notes.Length * ChordLeniency - 1e-9);
                        if (!_chordTries.TryGetValue(chord.Id, out var best) || !best.Attack || _lastRinging >= best.Ringing)
                            _chordTries[chord.Id] = (_lastRinging, needed, true, _lastMissing);
                    }
                    continue;
                }

                double hitTime = chord.NeedsNoAttack || attack <= _lastOnsetUsed
                    ? Math.Max(analysisTime, chord.Time - EarlyWindow)
                    : attack;
                if (!chord.NeedsNoAttack)
                    _lastOnsetUsed = attack;

                _resolved.Add(chord.Id);
                foreach (var note in chord.Notes)
                {
                    outputs.Add(new DetectorOutput(hitTime, DetectorOutput.Kind.Fret, note.String, note.Fret, chord.Id));
                    _held.Remove(note.String);
                }
                foreach (var note in chord.Notes)
                {
                    outputs.Add(new DetectorOutput(hitTime, DetectorOutput.Kind.Strike, note.String, note.Fret, chord.Id));
                    if (chord.EndTime > chord.Time)
                        _held[note.String] = (note.Fret, note.Midi, chord.EndTime, time);
                }
                break; // one chord per hop
            }

            // Keep the resolved set small
            if (_resolved.Count > 512)
            {
                var live = new HashSet<int>();
                foreach (var chord in chords)
                    live.Add(chord.Id);
                _resolved.IntersectWith(live);
            }
        }

        private bool Matches(ExpectedChord chord, double attack, bool strumming)
        {
            if (chord.Notes.Length == 1)
            {
                var note = chord.Notes[0];
                double midi = DetectPitch(note.Midi);
                CurrentMidi = midi;
                if (!double.IsNaN(midi))
                {
                    // Accept octave errors: the detector sometimes locks onto the 2nd harmonic (or a sub-octave)
                    double error = midi - note.Midi;
                    double bestFolded = error;
                    foreach (double octave in new[] { 0.0, -12.0, 12.0 })
                    {
                        if (Math.Abs(error + octave) < Math.Abs(bestFolded))
                        {
                            bestFolded = error + octave;
                        }
                    }

                    if (Math.Abs(bestFolded) <= 0.48)
                    {
                        RecordIntonationSample(bestFolded * 100.0, note.String, missedFromPitchDrift: Math.Abs(bestFolded) > PitchTolerance);
                    }

                    if (Math.Abs(bestFolded) <= PitchTolerance)
                    {
                        return true;
                    }
                }

                // A clear pitch that isn't this note is a wrong note
                if (!double.IsNaN(midi))
                    return false;

                // No clear pitch (weak fundamental on bass, noisy signal): fall back to the energy check, as long as
                // most of the sound is this note
                if (!IsRinging(note.Midi, StringEnergyShare * 3))
                    return false;
                double notePurity = ExplainedShare(chord);
                NotePurity(chord, notePurity);
                return notePurity >= ChordPurity;
            }

            // Strings heard ringing since this pick (a string clear at the attack can sink into the mix later)
            int heardMask = 0;
            if (!double.IsNaN(attack) && _heardSincePick.TryGetValue(chord.Id, out var previous) && previous.Attack == attack)
                heardMask = previous.Mask;
            int ringing = 0;
            string missing = string.Empty;
            for (int i = 0; i < chord.Notes.Length && i < 31; i++)
            {
                var note = chord.Notes[i];
                if ((heardMask & (1 << i)) != 0 || IsRinging(note.Midi, StringEnergyShare, chord))
                {
                    heardMask |= 1 << i;
                    ringing++;
                }
                else
                {
                    missing += (missing.Length > 0 ? "," : "") + $"s{note.String}f{note.Fret}";
                }
            }
            if (!double.IsNaN(attack))
            {
                _heardSincePick[chord.Id] = (attack, heardMask);
                if (_heardSincePick.Count > 256)
                    _heardSincePick.Clear();
            }
            if (strumming)
                return false;
            _lastRinging = ringing;
            _lastMissing = missing.Length > 0 ? "not heard: " + missing : "";
            if (ringing < Math.Ceiling(chord.Notes.Length * ChordLeniency - 1e-9))
            {
                if (ringing >= 2)
                {
                    ExplainedShare(chord);
                    if (double.IsFinite(_lastChordPeakCentsOffset) && Math.Abs(_lastChordPeakCentsOffset) >= 18.0)
                    {
                        RecordIntonationSample(_lastChordPeakCentsOffset, -1, missedFromPitchDrift: true);
                    }
                }
                return false;
            }

            // The right notes are there; now make sure other notes aren't (most chords "contain" open strings'
            // octaves and harmonics, so a wrong chord can pass the check above)
            double purity = ExplainedShare(chord);
            NotePurity(chord, purity);
            if (purity < ChordPurity)
            {
                if (double.IsFinite(_lastChordPeakCentsOffset) && Math.Abs(_lastChordPeakCentsOffset) >= 18.0)
                {
                    RecordIntonationSample(_lastChordPeakCentsOffset, -1, missedFromPitchDrift: true);
                }
                _lastMissing = $"other notes ringing (best {_bestPurity[chord.Id] * 100:0}% of the sound fit, needed {ChordPurity * 100:0}%)";
                return false;
            }
            if (double.IsFinite(_lastChordPeakCentsOffset))
            {
                RecordIntonationSample(_lastChordPeakCentsOffset, -1, missedFromPitchDrift: false);
            }
            RecordHitPurity(purity);
            return true;
        }

        private void NotePurity(ExpectedChord chord, double purity)
        {
            if (!_bestPurity.TryGetValue(chord.Id, out double best) || purity > best)
                _bestPurity[chord.Id] = purity;
            if (_bestPurity.Count > 256)
                _bestPurity.Clear();
        }

        /// <summary>Logs how well chords that counted fit, every 20 chords, so the threshold can be tuned.</summary>
        private void RecordHitPurity(double purity)
        {
            _hitPurities.Add(purity);
            if (_hitPurities.Count < 20)
                return;
            _hitPurities.Sort();
            YargLogger.LogFormatInfo("Real guitar: last 20 chords fit {0:0}% at worst, {1:0}% typically",
                _hitPurities[0] * 100, _hitPurities[_hitPurities.Count / 2] * 100);
            _hitPurities.Clear();
        }

        // ------------------------------------------------------------------------------------------------
        // Held notes

        private void UpdateHeldNotes(double time, double db, List<DetectorOutput> outputs)
        {
            if (_held.Count == 0)
                return;

            List<int>? release = null;
            List<(int String, (int, double, double, double) Value)>? heard = null;
            foreach (var pair in _held)
            {
                var (fret, midi, end, lastHeard) = pair.Value;
                if (time >= end)
                {
                    (release ??= new List<int>()).Add(pair.Key); // finished: nothing to send
                    continue;
                }

                bool ringing = db >= NoiseGateDb && IsRinging(midi, StringEnergyShare);
                if (ringing)
                {
                    (heard ??= new()).Add((pair.Key, (fret, midi, end, time)));
                }
                else if (time - lastHeard >= ReleaseAfter)
                {
                    outputs.Add(new DetectorOutput(time, DetectorOutput.Kind.Fret, pair.Key, -1, -1));
                    (release ??= new List<int>()).Add(pair.Key);
                }
            }

            if (heard != null)
            {
                foreach (var (stringIndex, value) in heard)
                    _held[stringIndex] = value;
            }
            if (release != null)
            {
                foreach (int stringIndex in release)
                    _held.Remove(stringIndex);
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Level and onsets

        private void CopyWindow()
        {
            // Oldest sample first
            int first = WINDOW - _ringPosition;
            Array.Copy(_ring, _ringPosition, _window, 0, first);
            Array.Copy(_ring, 0, _window, first, _ringPosition);
        }

        private double LevelDb(int start, int count)
        {
            double sum = 0;
            for (int i = start; i < start + count; i++)
                sum += _window[i] * (double) _window[i];
            double rms = Math.Sqrt(sum / count);
            return rms > 1e-9 ? 20 * Math.Log10(rms) : -120;
        }

        private void DetectOnset(double time, double db)
        {
            // Minimum level over the last 120 ms: a pick attack rises well above it
            _levels.Enqueue((time, db));
            while (_levels.Count > 0 && _levels.Peek().Time < time - 0.12)
                _levels.Dequeue();

            double minimum = db;
            foreach (var (_, level) in _levels)
                minimum = Math.Min(minimum, level);

            bool rising = db - _previousHopDb >= OnsetRiseDb * 0.25;
            if (db >= NoiseGateDb && db - minimum >= OnsetRiseDb && rising && time - _lastOnsetTime > 0.05)
            {
                // Time the attack at the start of this hop
                _lastOnsetTime = time - HOP / (double) SampleRate;
            }
            _previousHopDb = db;
        }

        // ------------------------------------------------------------------------------------------------
        // Pitch (YIN, de Cheveigné & Kawahara 2002)

        /// <summary>
        /// The pitch (MIDI) of the newest pitch window, searching about an octave either side of the expected
        /// pitch (which keeps the cost down), or NaN if no clear pitch.
        /// </summary>
        private double DetectPitch(double expectedMidi)
        {
            const double threshold = 0.15;
            double expectedPeriod = SampleRate / (440 * Math.Pow(2, (expectedMidi - 69) / 12));

            // Low notes (bass) need a longer window to fit two periods
            int pitchWindow = expectedPeriod * 1.3 > PITCH_WINDOW / 2 ? WINDOW : PITCH_WINDOW;
            int start = WINDOW - pitchWindow;
            int half = pitchWindow / 2;
            int minLag = Math.Max(2, (int) Math.Max(SampleRate / MAX_FREQUENCY, expectedPeriod / 2.3));
            int maxLag = Math.Min(half - 1, (int) Math.Min(SampleRate / MIN_FREQUENCY, expectedPeriod * 2.3));
            if (maxLag <= minLag)
                return double.NaN;

            _yin[0] = 1;
            double running = 0;
            for (int lag = 1; lag <= maxLag; lag++)
            {
                double sum = 0;
                for (int i = 0; i < half; i++)
                {
                    double delta = _window[start + i] - _window[start + i + lag];
                    sum += delta * delta;
                }
                running += sum;
                _yin[lag] = running > 0 ? (float) (sum * lag / running) : 1f;
            }

            int best = -1;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                if (_yin[lag] < threshold)
                {
                    while (lag + 1 <= maxLag && _yin[lag + 1] < _yin[lag])
                        lag++;
                    best = lag;
                    break;
                }
            }
            if (best < 0)
                return double.NaN;

            // Parabolic interpolation around the dip
            double refined = best;
            if (best > 1 && best < maxLag)
            {
                double a = _yin[best - 1], b = _yin[best], c = _yin[best + 1];
                double denominator = a - 2 * b + c;
                if (Math.Abs(denominator) > 1e-12)
                    refined = best + 0.5 * (a - c) / denominator;
            }

            double frequency = SampleRate / refined;
            return 69 + 12 * Math.Log(frequency / 440, 2);
        }

        /// <summary>
        /// Full-range chromatic YIN pitch detection across the guitar/bass spectrum (35 Hz..1400 Hz) using the
        /// full 4096-sample window so low strings and high capoed strings resolve cleanly without a target hint.
        /// </summary>
        private double DetectChromaticPitch()
        {
            const double threshold = 0.15;
            int half = WINDOW / 2;
            int minLag = Math.Max(2, (int) (SampleRate / MAX_FREQUENCY));
            int maxLag = Math.Min(half - 1, (int) (SampleRate / MIN_FREQUENCY));
            if (maxLag <= minLag)
            {
                return double.NaN;
            }

            _yin[0] = 1;
            double running = 0;
            for (int lag = 1; lag <= maxLag; lag++)
            {
                double sum = 0;
                for (int i = 0; i < half; i++)
                {
                    double delta = _window[i] - _window[i + lag];
                    sum += delta * delta;
                }
                running += sum;
                _yin[lag] = running > 0 ? (float) (sum * lag / running) : 1f;
            }

            int best = -1;
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                if (_yin[lag] < threshold)
                {
                    while (lag + 1 <= maxLag && _yin[lag + 1] < _yin[lag])
                    {
                        lag++;
                    }
                    best = lag;
                    break;
                }
            }
            if (best < 0)
            {
                return double.NaN;
            }

            double refined = best;
            if (best > 1 && best < maxLag)
            {
                double a = _yin[best - 1], b = _yin[best], c = _yin[best + 1];
                double denominator = a - 2 * b + c;
                if (Math.Abs(denominator) > 1e-12)
                {
                    refined = best + 0.5 * (a - c) / denominator;
                }
            }

            double frequency = SampleRate / refined;
            return 69 + 12 * Math.Log(frequency / 440, 2);
        }

        private void RecordIntonationSample(double cents, int stringIndex, bool missedFromPitchDrift)
        {
            if (!double.IsFinite(cents) || Math.Abs(cents) > 49.0)
            {
                return;
            }

            lock (_intonationLock)
            {
                int prevCount = _rollingPitchSampleCount;
                double current = Interlocked.CompareExchange(ref _rollingCentsBias, 0, 0);
                double next = prevCount == 0 ? cents : current + (cents - current) * 0.22;
                Interlocked.Exchange(ref _rollingCentsBias, next);
                _rollingPitchSampleCount = prevCount + 1;

                if (stringIndex >= 0 && stringIndex < _stringCentsBias.Length)
                {
                    double prevStr = _stringCentsBias[stringIndex];
                    _stringCentsBias[stringIndex] = double.IsNaN(prevStr) ? cents : prevStr + (cents - prevStr) * 0.30;
                }

                if (missedFromPitchDrift)
                {
                    _recentIntonationMissCount = Math.Min(20, _recentIntonationMissCount + 1);
                }
                else if (Math.Abs(cents) <= 15.0 && _recentIntonationMissCount > 0)
                {
                    _recentIntonationMissCount--;
                }
            }
        }

        private void AnalyzeCapoStrumCheck()
        {
            Span<double> targets = stackalloc double[6];
            int count;
            lock (_capoCheckLock)
            {
                if (!_capoCheckActive || _capoTargetCount <= 0)
                {
                    return;
                }
                count = Math.Min(_capoTargetCount, 6);
                for (int i = 0; i < count; i++)
                {
                    targets[i] = _capoTargets[i];
                }
            }

            // 1. Single-string / arpeggiated brush pass (high-precision YIN when one string dominates)
            double yinMidi = DetectChromaticPitch();
            int yinMatchedString = -1;
            double yinCents = double.NaN;
            if (double.IsFinite(yinMidi))
            {
                double bestDist = 0.45;
                for (int s = 0; s < count; s++)
                {
                    double dist = Math.Abs(yinMidi - targets[s]);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        yinMatchedString = s;
                        yinCents = (yinMidi - targets[s]) * 100.0;
                    }
                }
            }

            // 2. Simultaneous 6-string strum pass via isolated harmonic log-power parabolic peak interpolation
            EnsureSpectrum();
            double binWidth = SampleRate / (double) WINDOW;
            int lowBin = Math.Max(2, (int) (75.0 / binWidth));
            int highBin = Math.Min(_power.Length - 2, (int) (2800.0 / binWidth));
            double strongest = 0.0;
            for (int b = lowBin; b <= highBin; b++)
            {
                if (_power[b] > strongest) strongest = _power[b];
            }

            Span<double> specCents = stackalloc double[6];
            for (int s = 0; s < 6; s++) specCents[s] = double.NaN;

            if (strongest > 0.0)
            {
                for (int s = 0; s < count; s++)
                {
                    if (!IsRinging(targets[s], 0.018))
                    {
                        continue;
                    }

                    double f0 = 440.0 * Math.Pow(2.0, (targets[s] - 69.0) / 12.0);
                    double weightedCentsSum = 0.0;
                    double weightTotal = 0.0;

                    for (int h = 1; h <= 4; h++)
                    {
                        double expectedFreq = f0 * h;
                        if (expectedFreq < 90.0 || expectedFreq > 2700.0)
                        {
                            continue;
                        }

                        double expectedHarmMidi = targets[s] + 12.0 * Math.Log(h, 2.0);
                        // Skip harmonics that collide with any other string's 1..4 harmonics so low E never masks B or high e
                        bool collides = false;
                        for (int other = 0; other < count; other++)
                        {
                            if (other == s) continue;
                            for (int oh = 1; oh <= 4; oh++)
                            {
                                double otherHarmMidi = targets[other] + 12.0 * Math.Log(oh, 2.0);
                                if (Math.Abs(expectedHarmMidi - otherHarmMidi) < 0.55)
                                {
                                    collides = true;
                                    break;
                                }
                            }
                            if (collides) break;
                        }
                        if (collides)
                        {
                            continue;
                        }

                        double lowSearchHz = expectedFreq * Math.Pow(2.0, -0.45 / 12.0);
                        double highSearchHz = expectedFreq * Math.Pow(2.0, 0.45 / 12.0);
                        int bFrom = Math.Max(lowBin, (int) Math.Floor(lowSearchHz / binWidth));
                        int bTo = Math.Min(highBin, (int) Math.Ceiling(highSearchHz / binWidth));

                        int bestBin = -1;
                        float bestPow = 0f;
                        for (int b = bFrom; b <= bTo; b++)
                        {
                            float p = _power[b];
                            if (p >= strongest * 0.015 && p >= _power[b - 1] && p >= _power[b + 1] && p > bestPow)
                            {
                                bestPow = p;
                                bestBin = b;
                            }
                        }

                        if (bestBin > 1 && bestBin < _power.Length - 1)
                        {
                            double a = Math.Log(_power[bestBin - 1] + 1e-20);
                            double b = Math.Log(_power[bestBin] + 1e-20);
                            double c = Math.Log(_power[bestBin + 1] + 1e-20);
                            double denom = a - 2.0 * b + c;
                            double offset = Math.Abs(denom) > 1e-12 ? 0.5 * (a - c) / denom : 0.0;
                            double peakHz = (bestBin + offset) * binWidth;
                            double peakMidi = 69.0 + 12.0 * Math.Log(peakHz / 440.0, 2.0);
                            double cents = (peakMidi - expectedHarmMidi) * 100.0;
                            if (Math.Abs(cents) <= 45.0)
                            {
                                weightedCentsSum += cents * bestPow;
                                weightTotal += bestPow;
                            }
                        }
                    }

                    if (weightTotal > 0.0)
                    {
                        specCents[s] = weightedCentsSum / weightTotal;
                    }
                }
            }

            lock (_capoCheckLock)
            {
                if (!_capoCheckActive)
                {
                    return;
                }

                for (int s = 0; s < count; s++)
                {
                    double sample = (s == yinMatchedString && double.IsFinite(yinCents))
                        ? yinCents
                        : specCents[s];
                    if (double.IsFinite(sample))
                    {
                        double prev = _capoMeasuredCents[s];
                        _capoMeasuredCents[s] = double.IsNaN(prev) ? sample : prev + (sample - prev) * 0.40;
                    }
                }
            }
        }

        // ------------------------------------------------------------------------------------------------
        // Spectrum and per-string energy

        /// <summary>
        /// Whether a pitch is ringing: enough of the sound's energy is at it and its harmonics, and more than at
        /// the notes a semitone either side (so a chord played a fret off doesn't count).
        /// </summary>
        private bool IsRinging(double midi, double minimumShare, ExpectedChord? chord = null)
        {
            double share = StringShare(midi, 1);
            if (share < minimumShare)
                return false;

            // Compare against the neighbours on harmonics high enough that a semitone spans a few frequency bins
            // (low fundamentals sit too close together to tell apart)
            double binWidth = SampleRate / (double) WINDOW;
            double f0 = 440 * Math.Pow(2, (midi - 69) / 12);
            int firstResolved = Math.Max(1, (int) Math.Ceiling(2.5 * binWidth / (f0 * (Math.Pow(2, 1 / 12.0) - 1))));
            double own = StringShare(midi, firstResolved);

            // In a chord, a neighbour a semitone away is often another string's note or one of its harmonics
            // (B and C in Cmaj7; F# is the 3rd harmonic of B in G major): that's the chord ringing, not this note
            // being played a fret off, so such neighbours aren't compared against
            bool below = chord == null || !ChordCovers(chord, midi - 1);
            bool above = chord == null || !ChordCovers(chord, midi + 1);
            if (!below && !above)
                return true;
            double neighbours = Math.Max(below ? StringShare(midi - 1, firstResolved) : 0,
                above ? StringShare(midi + 1, firstResolved) : 0);
            return own > neighbours * 1.15;
        }

        private void ReportMiss(ExpectedChord chord)
        {
            if (chord.Notes.Length < 2 || _resolved.Contains(chord.Id) || !_missReported.Add(chord.Id) ||
                _missLogs >= MAX_MISS_LOGS)
            {
                return;
            }
            _missLogs++;

            if (!_chordTries.TryGetValue(chord.Id, out var tried))
            {
                YargLogger.LogFormatInfo("Real guitar: missed chord at {0:0.00}s: nothing played near it", chord.Time);
            }
            else if (!tried.Attack)
            {
                YargLogger.LogFormatInfo("Real guitar: missed chord at {0:0.00}s: no strum heard within the timing window",
                    chord.Time);
            }
            else
            {
                YargLogger.LogFormatInfo<double, int, int, int, string>("Real guitar: missed chord at {0:0.00}s: {1} of {2} strings heard (needed {3}); {4}",
                    chord.Time, tried.Ringing, chord.Notes.Length, tried.Needed, tried.Missing);
            }
            _chordTries.Remove(chord.Id);
        }

        /// <summary>Whether <paramref name="midi"/> is (within a quarter tone) a note of the chord or one of its first
        /// six harmonics.</summary>
        private static bool ChordCovers(ExpectedChord chord, double midi)
        {
            foreach (var note in chord.Notes)
            {
                for (int harmonic = 1; harmonic <= 6; harmonic++)
                {
                    double pitch = note.Midi + 12 * Math.Log(harmonic, 2);
                    double distance = midi - pitch;
                    // the same pitch class an octave or two up counts too (octave strings / harmonics)
                    distance -= 12 * Math.Round(distance / 12);
                    if (Math.Abs(distance) < 0.5)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Share of the sound (60 Hz–1.5 kHz, by spectral peak) that sits at the chord's notes or their harmonics.
        /// </summary>

        // Peaks fainter than this (relative to the loudest) are ignored: hiss, pick noise
        private const double PeakFloor = 0.02;

        private double ExplainedShare(ExpectedChord chord)
        {
            EnsureSpectrum();

            // Spectral peaks, their frequency refined between bins, each checked against the chord's harmonics:
            // far sharper than summing bins (at the low end a bin is wider than a semitone)
            double binWidth = SampleRate / (double) WINDOW;
            int low = Math.Max(2, (int) (60 / binWidth));
            int high = Math.Min(_power.Length - 2, (int) (1500 / binWidth));
            double strongest = 0;
            for (int bin = low; bin <= high; bin++)
                strongest = Math.Max(strongest, _power[bin]);
            if (strongest <= 0)
                return 0;

            double total = 0, explained = 0;
            double driftWeightedCents = 0, driftWeight = 0;
            for (int bin = low; bin <= high; bin++)
            {
                float p = _power[bin];
                if (p < strongest * PeakFloor || p < _power[bin - 1] || p < _power[bin + 1])
                    continue;

                // Parabolic interpolation on log power
                double a = Math.Log(_power[bin - 1] + 1e-20), b = Math.Log(p + 1e-20), c = Math.Log(_power[bin + 1] + 1e-20);
                double denominator = a - 2 * b + c;
                double offset = Math.Abs(denominator) > 1e-12 ? 0.5 * (a - c) / denominator : 0;
                double frequency = (bin + offset) * binWidth;
                double energy = p + _power[bin - 1] + _power[bin + 1];
                total += energy;
                if (FitsChord(chord, frequency))
                    explained += energy;

                if (p >= strongest * 0.08 && TryFindNearestChordHarmonicOffsetCents(chord, frequency, out double peakCents))
                {
                    driftWeightedCents += peakCents * energy;
                    driftWeight += energy;
                }
            }
            _lastChordPeakCentsOffset = driftWeight > 0 ? driftWeightedCents / driftWeight : double.NaN;
            return total > 0 ? explained / total : 0;
        }

        private static bool TryFindNearestChordHarmonicOffsetCents(ExpectedChord chord, double frequency, out double centsOffset)
        {
            centsOffset = double.NaN;
            double midi = 69.0 + 12.0 * Math.Log(frequency / 440.0, 2.0);
            double bestAbs = 0.46; // +/- 46 cents captures sharp capo pulls (> 35c) right past FitsChord's boundary
            bool found = false;
            foreach (var note in chord.Notes)
            {
                for (int harmonic = 1; harmonic <= 6; harmonic++)
                {
                    double diff = midi - (note.Midi + 12.0 * Math.Log(harmonic, 2.0));
                    double abs = Math.Abs(diff);
                    if (abs < bestAbs)
                    {
                        bestAbs = abs;
                        centsOffset = diff * 100.0;
                        found = true;
                    }
                }
            }
            return found;
        }

        /// <summary>Whether a frequency is (within 35 cents) one of the chord's notes or their first 12 harmonics.</summary>
        private static bool FitsChord(ExpectedChord chord, double frequency)
        {
            double midi = 69 + 12 * Math.Log(frequency / 440, 2);
            foreach (var note in chord.Notes)
            {
                for (int harmonic = 1; harmonic <= 12; harmonic++)
                {
                    if (Math.Abs(midi - (note.Midi + 12 * Math.Log(harmonic, 2))) < 0.35)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Share of the sound's energy (35 Hz–5 kHz) at a pitch's fundamental and first harmonics, each within
        /// a quarter tone.
        /// </summary>
        private double StringShare(double midi, int firstHarmonic)
        {
            EnsureSpectrum();

            double binWidth = SampleRate / (double) WINDOW;
            int low = (int) (MIN_FREQUENCY / binWidth);
            int high = Math.Min(_power.Length - 1, (int) (5000 / binWidth));
            double total = 0;
            for (int bin = low; bin <= high; bin++)
                total += _power[bin];
            if (total <= 0)
                return 0;

            double f0 = 440 * Math.Pow(2, (midi - 69) / 12);
            double energy = 0;
            for (int harmonic = firstHarmonic; harmonic < firstHarmonic + 4; harmonic++)
            {
                double frequency = f0 * harmonic;
                double spread = frequency * (Math.Pow(2, 0.5 / 12) - 1); // a quarter tone either side
                int from = Math.Max(low, (int) Math.Floor((frequency - spread) / binWidth));
                int to = Math.Min(high, (int) Math.Ceiling((frequency + spread) / binWidth));
                for (int bin = from; bin <= to; bin++)
                    energy += _power[bin];
            }
            return energy / total;
        }

        private void EnsureSpectrum()
        {
            if (_spectrumValid)
                return;

            for (int i = 0; i < WINDOW; i++)
            {
                _real[i] = _window[i] * _hann[i];
                _imag[i] = 0;
            }
            Fft(_real, _imag);
            for (int i = 0; i < _power.Length; i++)
                _power[i] = _real[i] * _real[i] + _imag[i] * _imag[i];
            _spectrumValid = true;
        }

        /// <summary>In-place radix-2 FFT.</summary>
        private static void Fft(float[] real, float[] imag)
        {
            int n = real.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1)
                    j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (real[i], real[j]) = (real[j], real[i]);
                    (imag[i], imag[j]) = (imag[j], imag[i]);
                }
            }

            for (int length = 2; length <= n; length <<= 1)
            {
                double angle = -2 * Math.PI / length;
                float wr = (float) Math.Cos(angle), wi = (float) Math.Sin(angle);
                for (int i = 0; i < n; i += length)
                {
                    float cr = 1, ci = 0;
                    for (int k = 0; k < length / 2; k++)
                    {
                        int a = i + k, b = i + k + length / 2;
                        float tr = real[b] * cr - imag[b] * ci;
                        float ti = real[b] * ci + imag[b] * cr;
                        real[b] = real[a] - tr;
                        imag[b] = imag[a] - ti;
                        real[a] += tr;
                        imag[a] += ti;
                        float next = cr * wr - ci * wi;
                        ci = cr * wi + ci * wr;
                        cr = next;
                    }
                }
            }
        }
    }
}
