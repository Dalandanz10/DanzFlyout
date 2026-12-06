
using System;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace DanzFlyout
{
    internal sealed class AudioCaptureService : IMMNotificationClient
    {
        private const int ConnectTimeoutMs = 4000;

        private readonly AudioAnalyzer _analyzer;
        private readonly Func<bool> _isPaused;
        private readonly Action<string> _log;

        private MMDeviceEnumerator? _deviceEnumerator;
        private WasapiLoopbackCapture? _capture;

        private readonly SemaphoreSlim _audioInitLock = new(1, 1);
        private readonly object _captureSwapLock = new();
        private readonly object _enumLock = new();

        private volatile bool _stopping;
        private int _started;
        private int _audioGeneration;
        private int _isReconnecting;
        private int _reconnectRequested;
        private int _forceReconnect;

        private long _lastAudioDataTicks;
        private long _lastWatchdogKick;
        private long _emptyBufferCount;
        private long _audioDebugDataCount;

        private string? _captureDeviceId;
        private Thread? _watchdogThread;

        public AudioCaptureService(
            AudioAnalyzer analyzer,
            Func<bool> isPaused,
            Action<string> logger)
        {
            _analyzer = analyzer;
            _isPaused = isPaused;
            _log = logger;
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;

            _log("AudioCaptureService: starting.");

            _lastAudioDataTicks = Environment.TickCount64;

            _watchdogThread = new Thread(AudioWatchdogLoop)
            {
                IsBackground = true,
                Name = "DanzFlyout.AudioWatchdog"
            };

            _watchdogThread.Start();

            _ = Task.Run(async () =>
            {
                bool ok = await SafeInitAudioAsync();
                _log($"Initial audio initialization finished. Success={ok}");
            });
        }

        public void Stop()
        {
            if (_stopping)
                return;

            _stopping = true;

            // Invalidate any connection attempt still running.
            Interlocked.Increment(ref _audioGeneration);

            DisposeExistingCapture();
            ResetEnumeratorInBackground();

            _log("AudioCaptureService: stopping.");
        }

        private MMDeviceEnumerator EnsureEnumerator()
        {
            lock (_enumLock)
            {
                if (_stopping)
                    throw new ObjectDisposedException(nameof(AudioCaptureService));

                if (_deviceEnumerator == null)
                {
                    var enumerator = new MMDeviceEnumerator();
                    enumerator.RegisterEndpointNotificationCallback(this);
                    _deviceEnumerator = enumerator;
                }

                return _deviceEnumerator;
            }
        }

        private void ResetEnumeratorInBackground()
        {
            MMDeviceEnumerator? old;

            lock (_enumLock)
            {
                old = _deviceEnumerator;
                _deviceEnumerator = null;
            }

            if (old == null)
                return;

            var thread = new Thread(() =>
            {
                try { old.UnregisterEndpointNotificationCallback(this); }
                catch { }

                try { old.Dispose(); }
                catch { }
            })
            {
                IsBackground = true,
                Name = "DanzFlyout.EnumDispose"
            };

            thread.Start();
        }

        private void DisposeCaptureInBackground(
            WasapiLoopbackCapture capture)
        {
            try { capture.DataAvailable -= OnAudioDataAvailable; }
            catch { }

            try { capture.RecordingStopped -= OnCaptureStopped; }
            catch { }

            var thread = new Thread(() =>
            {
                try { capture.StopRecording(); }
                catch { }

                try { capture.Dispose(); }
                catch { }

                _log("Old capture disposed (background).");
            })
            {
                IsBackground = true,
                Name = "DanzFlyout.CaptureDispose"
            };

            thread.Start();
        }

        private void DisposeExistingCapture()
        {
            WasapiLoopbackCapture? capture;

            lock (_captureSwapLock)
            {
                capture = _capture;
                _capture = null;
                _captureDeviceId = null;
            }

            if (capture != null)
                DisposeCaptureInBackground(capture);
        }

        private bool IsCurrentCapture(object? sender)
        {
            lock (_captureSwapLock)
                return ReferenceEquals(sender, _capture);
        }

        private string? CurrentCaptureDeviceId
        {
            get
            {
                lock (_captureSwapLock)
                    return _captureDeviceId;
            }
        }

        private async Task<bool> SafeInitAudioAsync(bool force = false)
        {
            if (_stopping)
                return false;

            if (!await _audioInitLock.WaitAsync(ConnectTimeoutMs))
            {
                _log("SafeInitAudioAsync: lock wait timed out.");
                return false;
            }

            try
            {
                if (_stopping)
                    return false;

                int gen = Interlocked.Increment(ref _audioGeneration);

                _log(
                    $"SafeInitAudioAsync: attempt gen={gen}, force={force}.");

                var work = Task.Run(() => ConnectCore(gen, force));

                var finished = await Task.WhenAny(
                    work,
                    Task.Delay(ConnectTimeoutMs));

                if (finished != work)
                {
                    Interlocked.Increment(ref _audioGeneration);

                    _log(
                        "SafeInitAudioAsync: attempt TIMED OUT, " +
                        "abandoning and resetting enumerator.");

                    ResetEnumeratorInBackground();
                    return false;
                }

                return await work;
            }
            catch (Exception ex)
            {
                _log(
                    $"SafeInitAudioAsync EXCEPTION: " +
                    $"{ex.GetType().Name}: {ex.Message}");

                return false;
            }
            finally
            {
                _audioInitLock.Release();
            }
        }

        private bool ConnectCore(int gen, bool force)
        {
            MMDevice? device = null;
            WasapiLoopbackCapture? capture = null;

            try
            {
                if (_stopping)
                    return false;

                var enumerator = EnsureEnumerator();

                device = enumerator.GetDefaultAudioEndpoint(
                    DataFlow.Render,
                    Role.Multimedia);

                if (device == null ||
                    device.State != DeviceState.Active)
                {
                    _log("ConnectCore: default endpoint missing or inactive.");
                    return false;
                }

                string id = device.ID;

                lock (_captureSwapLock)
                {
                    if (!force &&
                        _capture != null &&
                        id == _captureDeviceId)
                    {
                        _log(
                            "ConnectCore: capture already on the default " +
                            "device, keeping it.");

                        device.Dispose();
                        device = null;
                        return true;
                    }
                }

                _log($"ConnectCore: creating capture for {id}.");

                capture = new WasapiLoopbackCapture(device);
                device = null;

                capture.DataAvailable += OnAudioDataAvailable;
                capture.RecordingStopped += OnCaptureStopped;

                capture.StartRecording();

                WasapiLoopbackCapture? old = null;
                bool stale = false;

                lock (_captureSwapLock)
                {
                    if (_stopping ||
                        gen != Volatile.Read(ref _audioGeneration))
                    {
                        stale = true;
                    }
                    else
                    {
                        old = _capture;
                        _capture = capture;
                        _captureDeviceId = id;

                        Interlocked.Exchange(
                            ref _lastAudioDataTicks,
                            Environment.TickCount64);
                    }
                }

                if (stale)
                {
                    _log(
                        "ConnectCore: attempt was abandoned while starting, " +
                        "discarding its capture.");

                    DisposeCaptureInBackground(capture);
                    capture = null;
                    return false;
                }

                if (old != null)
                    DisposeCaptureInBackground(old);

                _log(
                    $"ConnectCore: capture running, format={capture.WaveFormat}.");

                return true;
            }
            catch (Exception ex)
            {
                _log(
                    $"ConnectCore EXCEPTION: " +
                    $"{ex.GetType().Name}: {ex.Message}");

                if (capture != null)
                    DisposeCaptureInBackground(capture);

                return false;
            }
            finally
            {
                try { device?.Dispose(); }
                catch { }
            }
        }

        private void OnCaptureStopped(
            object? sender,
            StoppedEventArgs e)
        {
            if (!IsCurrentCapture(sender))
                return;

            _log(
                $"RecordingStopped on the CURRENT capture " +
                $"({e.Exception?.GetType().Name ?? "no error"}), rebuilding.");

            Interlocked.Exchange(ref _forceReconnect, 1);
            ScheduleReconnect();
        }

        private void OnAudioDataAvailable(
            object? sender,
            WaveInEventArgs a)
        {
            long debugCount =
                Interlocked.Increment(ref _audioDebugDataCount);

            if (debugCount == 1 || debugCount % 500 == 0)
            {
                _log(
                    $"OnAudioDataAvailable: event #{debugCount}, " +
                    $"bytes={a.BytesRecorded}");
            }

            if (_stopping || _isPaused())
                return;

            if (a.BytesRecorded <= 0)
            {
                long empties =
                    Interlocked.Increment(ref _emptyBufferCount);

                if (empties == 1 || empties % 500 == 0)
                    _log($"OnAudioDataAvailable: empty buffer #{empties}");

                return;
            }

            long previousEmpties =
                Interlocked.Exchange(ref _emptyBufferCount, 0);

            if (previousEmpties > 0)
            {
                _log(
                    "OnAudioDataAvailable: audio data resumed after " +
                    $"{previousEmpties} empty buffers.");
            }

            if (sender is not WasapiLoopbackCapture capture)
            {
                _log(
                    "OnAudioDataAvailable: sender is not " +
                    "WasapiLoopbackCapture.");

                return;
            }

            if (!IsCurrentCapture(capture))
                return;

            Interlocked.Exchange(
                ref _lastAudioDataTicks,
                Environment.TickCount64);

            int channels = capture.WaveFormat.Channels;

            if (channels <= 0)
            {
                _log(
                    $"OnAudioDataAvailable: invalid channel count={channels}.");

                return;
            }

            _analyzer.Process(
                a.Buffer,
                a.BytesRecorded,
                capture.WaveFormat);
        }

        private (string Id, float Peak) ReadDefaultRenderState()
        {
            var enumerator = EnsureEnumerator();

            using var device = enumerator.GetDefaultAudioEndpoint(
                DataFlow.Render,
                Role.Multimedia);

            return (
                device.ID,
                device.AudioMeterInformation.MasterPeakValue);
        }

        private void AudioWatchdogLoop()
        {
            while (!_stopping)
            {
                Thread.Sleep(1000);

                try
                {
                    if (_stopping || _isPaused())
                        continue;

                    if (Volatile.Read(ref _isReconnecting) == 1)
                        continue;

                    long now = Environment.TickCount64;

                    if (now - _lastWatchdogKick < 4000)
                        continue;

                    // COM calls can stall during device transitions.
                    var read = Task.Run(ReadDefaultRenderState);

                    if (!read.Wait(1500))
                    {
                        _log(
                            "Watchdog: reading the default device timed out " +
                            "(Windows is busy).");

                        continue;
                    }

                    var (id, peak) = read.Result;

                    string? captureId = CurrentCaptureDeviceId;

                    if (captureId != null && id != captureId)
                    {
                        _lastWatchdogKick = now;

                        _log(
                            $"Watchdog: default device is {id} but " +
                            $"capturing {captureId}, reconnecting.");

                        ScheduleReconnect();
                        continue;
                    }

                    long idle =
                        now - Interlocked.Read(ref _lastAudioDataTicks);

                    if (idle > 2000 && peak > 0.002f)
                    {
                        _lastWatchdogKick = now;

                        _log(
                            $"Watchdog: device peak={peak:0.000} but " +
                            $"capture silent for {idle} ms, forcing rebuild.");

                        Interlocked.Exchange(ref _forceReconnect, 1);
                        ScheduleReconnect();
                    }
                }
                catch (Exception ex)
                {
                    _log(
                        $"Watchdog EXCEPTION: " +
                        $"{ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        private void ScheduleReconnect()
        {
            if (_stopping)
                return;

            _log("ScheduleReconnect: requested.");

            Interlocked.Exchange(ref _reconnectRequested, 1);

            if (Interlocked.Exchange(ref _isReconnecting, 1) == 1)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(250);

                    while (
                        Volatile.Read(ref _reconnectRequested) == 1 &&
                        !_stopping)
                    {
                        Interlocked.Exchange(ref _reconnectRequested, 0);

                        bool force =
                            Interlocked.Exchange(ref _forceReconnect, 0) == 1;

                        bool connected = false;

                        for (
                            int attempt = 0;
                            attempt < 12 && !_stopping;
                            attempt++)
                        {
                            connected =
                                await SafeInitAudioAsync(force);

                            _log(
                                $"Reconnect attempt {attempt + 1}/12 " +
                                $"result={connected}.");

                            if (connected)
                                break;

                            await Task.Delay(
                                Math.Min(100 * (attempt + 1), 1000));
                        }

                        if (!connected && !_stopping)
                        {
                            if (force)
                                Interlocked.Exchange(ref _forceReconnect, 1);

                            Interlocked.Exchange(ref _reconnectRequested, 1);
                            await Task.Delay(1000);
                        }
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _isReconnecting, 0);

                    if (
                        Volatile.Read(ref _reconnectRequested) == 1 &&
                        !_stopping)
                    {
                        ScheduleReconnect();
                    }
                }
            });
        }

        public void OnDefaultDeviceChanged(
            DataFlow flow,
            Role role,
            string defaultDeviceId)
        {
            if (flow != DataFlow.Render)
                return;

            _log(
                $"OnDefaultDeviceChanged: flow={flow}, role={role}, " +
                $"id={defaultDeviceId}");

            ScheduleReconnect();
        }

        public void OnDeviceStateChanged(
            string deviceId,
            DeviceState newState)
        {
            _log(
                $"OnDeviceStateChanged: id={deviceId}, state={newState}");

            if (
                newState == DeviceState.Active ||
                newState == DeviceState.Unplugged ||
                newState == DeviceState.Disabled)
            {
                ScheduleReconnect();
            }
        }

        public void OnDeviceAdded(string pwstrDeviceId)
        {
        }

        public void OnDeviceRemoved(string deviceId)
        {
            _log($"OnDeviceRemoved: id={deviceId}");
            ScheduleReconnect();
        }

        public void OnPropertyValueChanged(
            string pwstrDeviceId,
            PropertyKey key)
        {
        }
    }
}
