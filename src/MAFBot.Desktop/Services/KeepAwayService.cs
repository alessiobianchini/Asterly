using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MAFBot.Desktop.Services
{
    /// <summary>
    /// Manages system power management to prevent screen sleep/lock while the bot is active.
    /// Uses Windows SetThreadExecutionState API via P/Invoke.
    /// </summary>
    public class KeepAwayService : IDisposable
    {
        [Flags]
        private enum ExecutionState : uint
        {
            ES_CONTINUOUS = 0x80000000,
            ES_SYSTEM_REQUIRED = 0x00000001,
            ES_DISPLAY_REQUIRED = 0x00000002,
            ES_AWAYMODE_REQUIRED = 0x00000040,
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

        private bool _isPreventingSleep;
        private CancellationTokenSource? _cts;
        private readonly SemaphoreSlim _semaphore = new(1, 1);

        public bool IsPreventingSleep => _isPreventingSleep;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                if (_isPreventingSleep) return;

                // Request system to stay awake
                SetThreadExecutionState(ExecutionState.ES_CONTINUOUS | ExecutionState.ES_SYSTEM_REQUIRED | ExecutionState.ES_DISPLAY_REQUIRED);
                
                _isPreventingSleep = true;
                _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                
                Console.WriteLine("[KeepAway] Sleep prevention enabled");
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            await _semaphore.WaitAsync(cancellationToken);
            try
            {
                if (!_isPreventingSleep) return;

                // Reset execution state to allow normal sleep behavior
                SetThreadExecutionState(ExecutionState.ES_CONTINUOUS);
                
                _isPreventingSleep = false;
                _cts?.Cancel();
                _cts?.Dispose();
                _cts = null;
                
                Console.WriteLine("[KeepAway] Sleep prevention disabled");
            }
            finally
            {
                _semaphore.Release();
            }
        }

        public void Dispose()
        {
            if (_isPreventingSleep)
            {
                SetThreadExecutionState(ExecutionState.ES_CONTINUOUS);
                _isPreventingSleep = false;
            }
            _cts?.Dispose();
            _semaphore.Dispose();
        }
    }
}
