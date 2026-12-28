using System;

namespace YARG.Core.Chart
{
    /// <summary>
    /// A range shift on the vocals track.
    /// </summary>
    public class VocalsRangeShift : ChartEvent, ICloneable<VocalsRangeShift>
    {
        public float MinimumPitch { get; private set; }
        public float MaximumPitch { get; private set; }

        public VocalsRangeShift(float minPitch, float maxPitch,
            double time, double timeLength, uint tick, uint tickLength)
            : base(time, timeLength, tick, tickLength)
        {
            MinimumPitch = minPitch;
            MaximumPitch = maxPitch;
        }

        public VocalsRangeShift(VocalsRangeShift other)
            : base(other)
        {
            MinimumPitch = other.MinimumPitch;
            MaximumPitch = other.MaximumPitch;
        }

        internal void TransposePitch(int semitones, float minPitch = 36f, float maxPitch = 84f)
        {
            if (semitones == 0)
            {
                return;
            }

            MinimumPitch = Math.Clamp(MinimumPitch + semitones, minPitch, maxPitch);
            MaximumPitch = Math.Clamp(MaximumPitch + semitones, minPitch, maxPitch);
        }

        public VocalsRangeShift Clone()
        {
            return new(this);
        }
    }
}