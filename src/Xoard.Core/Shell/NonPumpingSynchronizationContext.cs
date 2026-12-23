using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Xoard.Core.Shell;

/// <summary>
/// Контекст потока окна, который ждёт блокировки, не обрабатывая сообщения Windows. Всё остальное делает
/// обычный контекст окна (<paramref name="inner"/>).
/// </summary>
/// <remarks>
/// Обычное ожидание .NET в потоке окна (STA) — занятый <c>lock</c>, <c>WaitOne</c>, <c>Join</c> — само раздаёт
/// сообщения окна. Если это случилось внутри кадра или события WinUI (живые полосы каждый кадр берут блокировку
/// записи, которую держит звуковой поток), то пришедшее движение мыши попадает в WinUI посреди незаконченного
/// кадра, и он аварийно завершает программу: CXcpDispatcher::CheckReentrancy, 0xC000027B / E_UNEXPECTED.
/// Так Xoard 1.4.0–1.4.4 падал раз в несколько часов.
/// </remarks>
public sealed partial class NonPumpingSynchronizationContext : SynchronizationContext
{
    private const uint WaitFailed = 0xFFFFFFFF;

    private readonly SynchronizationContext inner;

    public NonPumpingSynchronizationContext(SynchronizationContext inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        this.inner = inner;
        SetWaitNotificationRequired();   // .NET будет звать Wait ниже вместо своего ожидания
    }

    public override void Post(SendOrPostCallback d, object? state) => inner.Post(d, state);

    public override void Send(SendOrPostCallback d, object? state) => inner.Send(d, state);

    public override SynchronizationContext CreateCopy() => new NonPumpingSynchronizationContext(inner);

    public override int Wait(IntPtr[] waitHandles, bool waitAll, int millisecondsTimeout)
    {
        ArgumentNullException.ThrowIfNull(waitHandles);
        var result = WaitForMultipleObjectsEx((uint)waitHandles.Length, waitHandles, waitAll, unchecked((uint)millisecondsTimeout), false);
        return result == WaitFailed ? throw new Win32Exception(Marshal.GetLastPInvokeError()) : unchecked((int)result);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForMultipleObjectsEx(uint count, IntPtr[] handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll,
        uint milliseconds, [MarshalAs(UnmanagedType.Bool)] bool alertable);
}
