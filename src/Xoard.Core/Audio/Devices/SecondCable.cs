using System.Text.RegularExpressions;

namespace Xoard.Core.Audio.Devices;

/// <summary>
/// Второй виртуальный кабель — отдельный микрофон для игры и звонков, чтобы они слышали Discord, а
/// Discord их (туннели). Подходят другие кабели того же автора: Hi-Fi Cable (бесплатный) и VB-CABLE
/// A, B, C, D. Чистые функции, без обращения к устройствам.
/// </summary>
/// <remarks>
/// Сам VB-CABLE вторым не бывает: с одним кабелем каждая программа слышала бы саму себя.
/// </remarks>
public static partial class SecondCable
{
    /// <summary>Где взять бесплатный Hi-Fi Cable (внизу страницы VB-CABLE).</summary>
    public const string DownloadUrl = "https://vb-audio.com/Cable/";

    /// <summary>Как называется микрофон Hi-Fi Cable в списке устройств.</summary>
    public const string DefaultCaptureName = "Hi-Fi Cable Output";

    /// <summary>Имя без скобок: «Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)» → «Hi-Fi Cable Output».</summary>
    public static string ShortName(string? friendlyName)
    {
        var bracket = friendlyName?.IndexOf(" (", StringComparison.Ordinal) ?? -1;
        var name = bracket > 0 ? friendlyName![..bracket] : friendlyName;
        return string.IsNullOrWhiteSpace(name) ? DefaultCaptureName : name;
    }

    /// <summary>
    /// Какой это кабель: 0 — Hi-Fi Cable, 1–4 — VB-CABLE A–D; null — не второй кабель. Меньшее число — раньше
    /// в очереди на выбор.
    /// </summary>
    public static int? Rank(string? friendlyName, string? adapterName)
    {
        var text = $"{friendlyName} {adapterName}";
        if (HiFi().IsMatch(text))
            return 0;
        var letter = Lettered().Match(text);
        return letter.Success ? char.ToUpperInvariant(letter.Groups[1].Value[0]) - 'A' + 1 : null;
    }

    /// <summary>Пара «вход, в который играем» и «микрофон, который слушает программа» одного кабеля.</summary>
    public static (AudioEndpointInfo? Render, AudioEndpointInfo? Capture) Select(
        IEnumerable<AudioEndpointInfo> outputs, IEnumerable<AudioEndpointInfo> inputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(inputs);
        var render = Best(outputs, EndpointFlow.Render, null);
        return render is null ? (null, null) : (render, Best(inputs, EndpointFlow.Capture, render.SecondCableRank));
    }

    private static AudioEndpointInfo? Best(IEnumerable<AudioEndpointInfo> devices, EndpointFlow flow, int? rank) => devices
        .Where(d => d.Flow == flow && d.State == EndpointState.Active && d.SecondCableRank is { } r && (rank is null || r == rank))
        .OrderBy(d => d.SecondCableRank)
        .ThenBy(d => d.Channels == 2 ? 0 : 1)
        .ThenBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
        .FirstOrDefault();

    // «Hi-Fi Cable Input (VB-Audio Hi-Fi Cable)», «HiFi-Cable»
    [GeneratedRegex(@"\bHi-?Fi[\s-]*Cable\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HiFi();

    // «CABLE-A Input (VB-Audio Cable A)»
    [GeneratedRegex(@"\b(?:VB-Audio Cable |CABLE-)([A-D])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Lettered();
}
