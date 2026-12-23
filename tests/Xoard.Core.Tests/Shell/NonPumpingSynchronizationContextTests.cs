using System.Runtime.InteropServices;
using Xoard.Core.Shell;

namespace Xoard.Core.Tests.Shell;

/// <summary>
/// Поток окна, ждущий занятую блокировку, не должен раздавать сообщения Windows: WinUI от этого падает
/// (вылеты 1.4.0–1.4.4). Проверка на настоящем STA-потоке с настоящим окном и сообщением.
/// </summary>
public sealed partial class NonPumpingSynchronizationContextTests
{
    private const uint WmProbe = 0x8001;

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>Сколько сообщений окно получило, пока его поток ждал занятую блокировку.</summary>
    private static int MessagesDuringWait(bool protectedContext, bool monitor)
    {
        var received = 0;
        var during = -1;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (protectedContext)
                    SynchronizationContext.SetSynchronizationContext(new NonPumpingSynchronizationContext(new SynchronizationContext()));

                var hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                Assert.NotEqual(IntPtr.Zero, hwnd);
                WndProc proc = (h, m, w, l) =>
                {
                    if (m == WmProbe)
                        received++;
                    return DefWindowProcW(h, m, w, l);
                };
                _ = SetWindowLongPtrW(hwnd, -4, Marshal.GetFunctionPointerForDelegate(proc));

                var gate = new Lock();
                var monitorGate = new object();
                using var held = new ManualResetEventSlim();
                var holder = new Thread(() =>
                {
                    if (monitor)
                        Monitor.Enter(monitorGate);
                    else
                        gate.Enter();
                    held.Set();
                    Thread.Sleep(150);
                    // Из другого потока: доставится, только если поток окна обрабатывает сообщения
                    _ = SendNotifyMessageW(hwnd, WmProbe, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(150);
                    if (monitor)
                        Monitor.Exit(monitorGate);
                    else
                        gate.Exit();
                });
                holder.Start();
                while (!held.IsSet)
                    Thread.SpinWait(100);

                if (monitor)
                {
                    lock (monitorGate)
                        during = received;
                }
                else
                {
                    lock (gate)
                        during = received;
                }

                GC.KeepAlive(proc);
                _ = DestroyWindow(hwnd);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return failure is null ? during : throw new InvalidOperationException("поток окна упал", failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Waiting_for_a_lock_does_not_dispatch_window_messages(bool monitor) =>
        Assert.Equal(0, MessagesDuringWait(protectedContext: true, monitor));

    /// <summary>Без своего контекста сообщения раздаются: если .NET это изменит, защита больше не нужна.</summary>
    [Fact]
    public void Without_the_context_dotnet_dispatches_them() =>
        Assert.Equal(1, MessagesDuringWait(protectedContext: false, monitor: false));

    [Fact]
    public void Wait_reports_signal_and_timeout()
    {
        var context = new NonPumpingSynchronizationContext(new SynchronizationContext());
        using var ready = new ManualResetEvent(true);
        using var never = new ManualResetEvent(false);

        Assert.Equal(1, context.Wait([never.SafeWaitHandle.DangerousGetHandle(), ready.SafeWaitHandle.DangerousGetHandle()], false, 1000));
        Assert.Equal(0x102, context.Wait([never.SafeWaitHandle.DangerousGetHandle()], false, 10));   // WAIT_TIMEOUT
    }

    [Fact]
    public void Posts_go_through_the_window_context()
    {
        var inner = new CountingContext();
        var context = new NonPumpingSynchronizationContext(inner);

        context.Post(_ => { }, null);
        context.CreateCopy().Post(_ => { }, null);

        Assert.Equal(2, inner.Posts);
    }

    private sealed class CountingContext : SynchronizationContext
    {
        public int Posts { get; private set; }

        public override void Post(SendOrPostCallback d, object? state) => Posts++;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendNotifyMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
}
