
using System;
using System.Threading;
using System.Windows.Threading;

namespace DanzFlyout.Services.Diagnostics
{
    public sealed class UiWatchdogService
    {
        private readonly Dispatcher _dispatcher;
        private readonly Action<string> _log;

        private Thread? _watchdogThread;

        private volatile bool _stopping;

        private long _uiHeartbeatTicks;
        private int _uiPingPending;
        private long _lastUiWarn;

        public UiWatchdogService(
            Dispatcher dispatcher,
            Action<string> log)
        {
            _dispatcher = dispatcher;
            _log = log;
        }

        public void Start()
        {
            if (_watchdogThread?.IsAlive == true)
                return;

            _stopping = false;
            _uiHeartbeatTicks = Environment.TickCount64;
            _uiPingPending = 0;
            _lastUiWarn = 0;

            _watchdogThread = new Thread(WatchdogLoop)
            {
                IsBackground = true,
                Name = "DanzFlyout.UIWatchdog"
            };

            _watchdogThread.Start();
        }

        public void Stop()
        {
            _stopping = true;
        }

        private void WatchdogLoop()
        {
            while (!_stopping)
            {
                Thread.Sleep(1000);

                if (_stopping)
                    break;

                try
                {
                    long tick = Environment.TickCount64;

                    if (Interlocked.Exchange(ref _uiPingPending, 1) == 0)
                    {
                        try
                        {
                            _dispatcher.BeginInvoke(
                                DispatcherPriority.Normal,
                                new Action(() =>
                                {
                                    Interlocked.Exchange(
                                        ref _uiHeartbeatTicks,
                                        Environment.TickCount64);

                                    Interlocked.Exchange(
                                        ref _uiPingPending,
                                        0);
                                }));
                        }
                        catch
                        {
                            Interlocked.Exchange(
                                ref _uiPingPending,
                                0);
                        }
                    }

                    long uiAge =
                        tick - Interlocked.Read(ref _uiHeartbeatTicks);

                    if (uiAge > 3000 && tick - _lastUiWarn > 5000)
                    {
                        _lastUiWarn = tick;
                        _log($"UI thread unresponsive for {uiAge} ms.");
                    }
                }
                catch
                {
                    // The watchdog must never crash the application.
                }
            }
        }
    }
}
