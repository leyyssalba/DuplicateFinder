using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace DuplicateFinder.Services;

/// <summary>
/// Zapobiega usypianiu systemu Windows podczas długich operacji (skanowanie, zapis tagów,
/// wyszukiwanie duplikatów, normalizacja głośności). Licznik referencji jest bezpieczny wątkowo:
/// stan wykonania ustawiany jest przy przejściu 0 -> 1 i zwalniany przy przejściu 1 -> 0.
/// </summary>
/// <remarks>
/// SetThreadExecutionState działa per wątek, a kontynuacje async mogą wracać na inne wątki.
/// Dlatego stan utrzymywany jest przez dedykowany wątek tła, który ustawia flagi przy starcie
/// i resetuje je (ES_CONTINUOUS) przed zakończeniem.
/// </remarks>
public static class PowerManagementService
{
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    private static readonly KeepAwakeController DefaultController = new(TrySetState);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    /// <summary>Czy blokada usypiania jest włączona (ustawienie użytkownika).</summary>
    public static bool IsEnabled
    {
        get => DefaultController.IsEnabled;
        set => DefaultController.IsEnabled = value;
    }

    /// <summary>Liczba aktywnych blokad (dla testów jednostkowych).</summary>
    public static int ActiveLockCount => DefaultController.ActiveLockCount;

    /// <summary>Czy stan „nie usypiaj” jest aktualnie utrzymywany przez wątek tła.</summary>
    public static bool IsKeepingAwake => DefaultController.IsKeepingAwake;

    public static IDisposable AcquireKeepAwake(string reason) =>
        DefaultController.AcquireKeepAwake(reason);

    private static void TrySetState(uint flags)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            uint previous = SetThreadExecutionState(flags);
            if (previous == 0)
                AppLogger.Warn($"SetThreadExecutionState(0x{flags:X8}) nie powiodło się (błąd Win32: {Marshal.GetLastWin32Error()}).");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Nie udało się zmienić stanu zasilania (SetThreadExecutionState).", ex);
        }
    }

    internal sealed class KeepAwakeController
    {
        private readonly object _lock = new();
        private readonly Action<uint> _setState;
        private int _activeCount;
        private ManualResetEventSlim? _releaseSignal;
        private Thread? _keeperThread;

        public KeepAwakeController(Action<uint> setState) => _setState = setState;

        public bool IsEnabled { get; set; } = true;

        public int ActiveLockCount => Volatile.Read(ref _activeCount);

        public bool IsKeepingAwake
        {
            get { lock (_lock) return _keeperThread != null; }
        }

        public IDisposable AcquireKeepAwake(string reason)
        {
            lock (_lock)
            {
                _activeCount++;
                if (_activeCount == 1 && IsEnabled)
                {
                    StartKeeper();
                    AppLogger.Info($"Blokada usypiania komputera włączona: {reason}");
                }
            }

            return new KeepAwakeHandle(this, reason);
        }

        private void Release(string reason)
        {
            lock (_lock)
            {
                if (_activeCount <= 0)
                    return;

                _activeCount--;
                if (_activeCount == 0 && _keeperThread != null)
                {
                    StopKeeper();
                    AppLogger.Info($"Blokada usypiania komputera zwolniona: {reason}");
                }
            }
        }

        private void StartKeeper()
        {
            var signal = new ManualResetEventSlim(false);
            var thread = new Thread(() => KeeperLoop(signal))
            {
                IsBackground = true,
                Name = "DuplicateFinder.KeepAwake"
            };
            _releaseSignal = signal;
            _keeperThread = thread;
            thread.Start();
        }

        private void StopKeeper()
        {
            _releaseSignal?.Set();
            _releaseSignal = null;
            _keeperThread = null;
        }

        private void KeeperLoop(ManualResetEventSlim signal)
        {
            _setState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
            try
            {
                signal.Wait();
            }
            finally
            {
                _setState(ES_CONTINUOUS);
                signal.Dispose();
            }
        }

        private sealed class KeepAwakeHandle : IDisposable
        {
            private readonly KeepAwakeController _owner;
            private readonly string _reason;
            private int _disposed;

            public KeepAwakeHandle(KeepAwakeController owner, string reason)
            {
                _owner = owner;
                _reason = reason;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    _owner.Release(_reason);
            }
        }
    }
}
