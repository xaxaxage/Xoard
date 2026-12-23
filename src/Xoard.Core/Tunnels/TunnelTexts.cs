namespace Xoard.Core.Tunnels;

/// <summary>Тексты карточки «Туннели»: что происходит и что выбрать в программе.</summary>
public static class TunnelTexts
{
    /// <summary>Строка под именем программы; пусто — туннель выключен.</summary>
    public static string Status(TunnelProgram program, string? secondMic) => program.State switch
    {
        TunnelState.TwoWay => "Слышат друг друга",
        TunnelState.Waiting => "Включён, ждёт звука",
        TunnelState.OneWay when secondMic is null => "В Discord слышно, обратно — нет",
        TunnelState.OneWay => $"В Discord слышно, обратно — нет: выберите в {program.Name} микрофон «{secondMic}»",
        TunnelState.Echo when secondMic is null =>
            $"Звук не идёт: в {program.Name} выбран CABLE Output, там услышали бы сами себя. Выберите обычный микрофон",
        TunnelState.Echo =>
            $"Звук не идёт: в {program.Name} выбран CABLE Output, там услышали бы сами себя. Выберите «{secondMic}»",
        _ => "",
    };

    /// <summary>Подсказка внизу карточки.</summary>
    public static string Hint(TunnelSnapshot s)
    {
        if (s.SecondMic is null)
            return "Чтобы в звонке и игре слышали Discord, нужен второй микрофон — бесплатный Hi-Fi Cable. Без него слышит только Discord.";
        return s.DiscordEcho
            ? $"В Discord выбран «{s.SecondMic}» — его друзья услышали бы сами себя. Выберите в Discord «CABLE Output»."
            : $"Микрофон в звонке и игре — «{s.SecondMic}», в Discord — «CABLE Output».";
    }

    /// <summary>Одна строка для раскладок без карточки.</summary>
    public static string Summary(TunnelSnapshot s)
    {
        if (s.Programs.Count == 0)
            return "Здесь появятся программы со звуком: звонок, игра, браузер";
        var on = s.Programs.Where(p => p.Enabled).ToList();
        return on.Count switch
        {
            0 => "Нажмите на программу, чтобы соединить её с Discord",
            1 => Status(on[0], s.SecondMic),
            _ when on.All(p => p.State == TunnelState.TwoWay) => "Слышат друг друга",
            _ => on.FirstOrDefault(p => p.State is TunnelState.Echo) is { } echo
                ? Status(echo, s.SecondMic)
                : $"Включено: {on.Count}. Подробнее — справа",
        };
    }
}
