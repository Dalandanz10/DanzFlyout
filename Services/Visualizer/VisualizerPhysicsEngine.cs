
using System;

namespace DanzFlyout
{
    /// <summary>
    /// Handles FFT-driven visualizer physics independently of WPF rendering.
    /// This class performs no UI operations and creates no per-frame objects.
    /// </summary>
    public sealed class VisualizerPhysicsEngine
    {
        private float[] _barHeights = Array.Empty<float>();
        private float[] _barReference = Array.Empty<float>();
        private float[] _barEnergies = Array.Empty<float>();

        private float _prevSub;
        private float _prevHigh;

        private float _subRef = 1e-5f;
        private float _highRef = 1e-5f;

        private float _kickEnvelope;
        private float _snareEnvelope;

        private float _visualPeakRef = 0.05f;

        public float[] BarHeights => _barHeights;

        public float KickEnvelope => _kickEnvelope;

        public float SnareEnvelope => _snareEnvelope;

        public float VisualPeakReference => _visualPeakRef;

        public void Resize(int count)
        {
            count = Math.Max(0, count);

            _barHeights = new float[count];
            _barReference = new float[count];
            _barEnergies = new float[count];

            _prevSub = 0f;
            _prevHigh = 0f;

            _subRef = 1e-5f;
            _highRef = 1e-5f;

            _kickEnvelope = 0f;
            _snareEnvelope = 0f;

            _visualPeakRef = 0.05f;
        }

        private static float Clamp01(float value)
        {
            return Math.Clamp(value, 0f, 1f);
        }

        private static float BandEnergy(float[] fft, int minBin, int maxBin)
        {
            if (fft.Length == 0)
                return 0f;

            int firstBin = Math.Clamp(minBin, 0, fft.Length - 1);
            int lastBin = Math.Clamp(maxBin, 0, fft.Length - 1);

            if (lastBin < firstBin)
                return 0f;

            float sum = 0f;
            int count = lastBin - firstBin + 1;

            for (int k = firstBin; k <= lastBin; k++)
            {
                float value = fft[k];
                sum += value * value;
            }

            return MathF.Sqrt(sum / count);
        }

        public void Process(float[] fft, float dt)
        {
            if (!float.IsFinite(dt) || dt <= 0f)
                return;

            int totalBars = _barHeights.Length;

            if (totalBars <= 0 || fft == null || fft.Length == 0)
                return;

            // Kick / bass energy.
            float kick = BandEnergy(fft, 1, 5);

            // Snare / percussion energy.
            float snare = BandEnergy(fft, 43, 128);

            // Positive spectral flux.
            float kickDelta = MathF.Max(0f, kick - _prevSub);
            float snareDelta = MathF.Max(0f, snare - _prevHigh);

            _prevSub = kick;
            _prevHigh = snare;

            // Adaptive reference floors.
            _subRef *= MathF.Exp(-dt * 0.35f);
            _highRef *= MathF.Exp(-dt * 0.35f);

            _subRef = MathF.Max(_subRef, kick);
            _highRef = MathF.Max(_highRef, snare);

            float kickHit = Clamp01(
                kickDelta / (_subRef * 0.08f + 1e-6f));

            float snareHit = Clamp01(
                snareDelta / (_highRef * 0.06f + 1e-6f));

            if (kickHit < 0.10f)
                kickHit = 0f;

            if (snareHit < 0.10f)
                snareHit = 0f;

            kickHit = MathF.Pow(kickHit, 0.55f);
            snareHit = MathF.Pow(snareHit, 0.50f);

            _kickEnvelope = MathF.Max(
                kickHit,
                _kickEnvelope * MathF.Exp(-dt * 9.0f));

            _snareEnvelope = MathF.Max(
                snareHit,
                _snareEnvelope * MathF.Exp(-dt * 11.0f));

            int center = totalBars / 2;

            // Calculate the current frame's spectral peak.
            float framePeak = 0f;

            for (int i = 0; i < totalBars; i++)
            {
                float t = (float)Math.Abs(i - center) /
                          Math.Max(1, center);

                int bin = Math.Clamp(
                    2 + (int)(t * 126),
                    0,
                    fft.Length - 1);

                float localSum = 0f;
                int localCount = 0;

                for (int k = Math.Max(0, bin - 1);
                     k <= Math.Min(fft.Length - 1, bin + 1);
                     k++)
                {
                    localSum += fft[k] * fft[k];
                    localCount++;
                }

                float local = MathF.Sqrt(
                    localSum / Math.Max(1, localCount));

                _barEnergies[i] = local;

                framePeak = MathF.Max(framePeak, local);
            }

            float peakAttack = 1f - MathF.Exp(-dt * 7.0f);
            float peakRelease = 1f - MathF.Exp(-dt * 0.75f);

            if (framePeak > _visualPeakRef)
            {
                _visualPeakRef +=
                    (framePeak - _visualPeakRef) * peakAttack;
            }
            else
            {
                _visualPeakRef +=
                    (framePeak - _visualPeakRef) * peakRelease;
            }

            _visualPeakRef = MathF.Max(_visualPeakRef, 1e-5f);

            // Calculate individual bar responses.
            for (int i = 0; i < totalBars; i++)
            {
                int dist = Math.Abs(i - center);

                float t = (float)dist / Math.Max(1, center);

                float bassRegion = MathF.Max(0f, 1f - (t / 0.65f));
                float highRegion = MathF.Max(0f, (t - 0.35f) / 0.65f);

                float bassWeight = MathF.Pow(bassRegion, 2.0f);
                float highWeight = MathF.Pow(highRegion, 2.0f);

                float groove =
                    (_kickEnvelope * bassWeight * 1.15f) +
                    (_snareEnvelope * highWeight * 1.05f);

                int bin = Math.Clamp(
                    2 + (int)(t * 126),
                    0,
                    fft.Length - 1);

                float local = _barEnergies[i];

                float reference = _barReference[i];

                if (reference < 1e-5f)
                    reference = local;

                float refAttack = 1f - MathF.Exp(-dt * 2.2f);
                float refRelease = 1f - MathF.Exp(-dt * 0.35f);

                if (local > reference)
                {
                    reference += (local - reference) * refAttack;
                }
                else
                {
                    reference += (local - reference) * refRelease;
                }

                reference = MathF.Max(reference, 1e-5f);
                _barReference[i] = reference;

                float loudness = Clamp01(local / reference);
                float shaped = MathF.Pow(loudness, 1.15f);

                float globalLevel = Clamp01(local / _visualPeakRef);

                float target =
                    (shaped * 0.76f) +
                    (globalLevel * 0.06f) +
                    (groove * 0.18f);

                target = Clamp01(target);

                float current = _barHeights[i];

                if (target > current)
                {
                    float rise = target - current;

                    if (rise > 0.025f)
                        current = target;
                }
                else
                {
                    float drop = current - target;

                    if (drop < 0.06f)
                    {
                        current = target;
                    }
                    else
                    {
                        float release = 1f - MathF.Exp(-dt * 18.0f);
                        current += (target - current) * release;
                    }
                }

                _barHeights[i] = Clamp01(current);
            }
        }
    }
}
