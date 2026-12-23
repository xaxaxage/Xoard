namespace Xoard.Core.Diagnostics;

/// <summary>
/// Короткие записи о том, что происходит со звуком (микрофон, петли программ, устройства), — чтобы после
/// вылета было видно, что шло перед ним. Куда писать, решает приложение (<see cref="Sink"/>).
/// </summary>
public static class Breadcrumbs
{
    /// <summary>Куда отправлять записи (null — никуда). Вызывается с любого потока.</summary>
    public static Action<string>? Sink { get; set; }

    public static void Write(string message) => Sink?.Invoke(message);
}
