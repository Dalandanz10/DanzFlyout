
using System;
using NAudio.Dsp;
using NAudio.Wave;

namespace DanzFlyout
{
    internal sealed class AudioAnalyzer
    {
        private const int FftLength = 1024;
        private const int FftM = 10;

        private readonly Complex[] _fftBufferL = new Complex[FftLength];
        private readonly Complex[] _fftBufferR = new Complex[FftLength];

        private readonly float[] _fftMagnitudes = new float[FftLength / 2];
        private readonly float[] _publishedSnapshot = new float[FftLength / 2];

        private readonly object _fftLock = new();
        private readonly object _snapshotLock = new();

        private int _fftPos;

        public void Process(byte[] buffer, int bytesRecorded, WaveFormat format)
        {
            if (bytesRecorded <= 0)
                return;

            int channels = format.Channels;

            if (channels <= 0)
                return;

            lock (_fftLock)
            {
                try
                {
                    if (format.Encoding == WaveFormatEncoding.IeeeFloat)
                    {
                        var waveBuffer = new WaveBuffer(buffer);
                        int sampleCount = bytesRecorded / 4;

                        for (int i = 0; i < sampleCount; i += channels)
                        {
                            float left = waveBuffer.FloatBuffer[i];
                            float right = channels > 1
                                ? waveBuffer.FloatBuffer[i + 1]
                                : left;

                            AddSample(left, right);
                        }
                    }
                    else
                    {
                        int sampleCount = bytesRecorded / 2;

                        for (int i = 0; i < sampleCount; i += channels)
                        {
                            short sampleLeft = BitConverter.ToInt16(buffer, i * 2);
                            short sampleRight = channels > 1
                                ? BitConverter.ToInt16(buffer, (i + 1) * 2)
                                : sampleLeft;

                            AddSample(
                                sampleLeft / 32768f,
                                sampleRight / 32768f);
                        }
                    }
                }
                catch
                {
                    // Preserve the existing capture callback's
                    // behavior: malformed buffers cannot break capture.
                }
            }
        }

        private void AddSample(float left, float right)
        {
            float window =
                0.5f * (1f - MathF.Cos(
                    2f * MathF.PI * _fftPos / (FftLength - 1)));

            _fftBufferL[_fftPos].X = left * window;
            _fftBufferL[_fftPos].Y = 0;

            _fftBufferR[_fftPos].X = right * window;
            _fftBufferR[_fftPos].Y = 0;

            _fftPos++;

            if (_fftPos >= 512)
            {
                ComputeFftMagnitudes();

                Array.Copy(_fftBufferL, 512, _fftBufferL, 0, 512);
                Array.Copy(_fftBufferR, 512, _fftBufferR, 0, 512);

                _fftPos = 0;
            }
        }

        private void ComputeFftMagnitudes()
        {
            FastFourierTransform.FFT(true, FftM, _fftBufferL);
            FastFourierTransform.FFT(true, FftM, _fftBufferR);

            int half = FftLength / 2;

            for (int i = 0; i < half; i++)
            {
                float magnitudeLeft = MathF.Sqrt(
                    (_fftBufferL[i].X * _fftBufferL[i].X) +
                    (_fftBufferL[i].Y * _fftBufferL[i].Y));

                float magnitudeRight = MathF.Sqrt(
                    (_fftBufferR[i].X * _fftBufferR[i].X) +
                    (_fftBufferR[i].Y * _fftBufferR[i].Y));

                _fftMagnitudes[i] =
                    (magnitudeLeft + magnitudeRight) * 0.5f;
            }

            lock (_snapshotLock)
            {
                Array.Copy(
                    _fftMagnitudes,
                    _publishedSnapshot,
                    _fftMagnitudes.Length);
            }
        }

        public void CopyLatestTo(float[] destination)
        {
            if (destination == null ||
                destination.Length < _publishedSnapshot.Length)
            {
                return;
            }

            lock (_snapshotLock)
            {
                Array.Copy(
                    _publishedSnapshot,
                    destination,
                    _publishedSnapshot.Length);
            }
        }
    }
}
