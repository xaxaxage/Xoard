using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Xoard.Core.Audio.Devices;
using Xoard.Core.Tunnels;

namespace Xoard.App.ViewModels;

/// <summary>Программа в карточке «Туннели».</summary>
public sealed partial class TunnelItem(MainViewModel host, string key, string name) : ObservableObject
{
    private bool applying;

    public string Key { get; } = key;

    public string Name { get; } = name;

    [ObservableProperty]
    public partial bool IsOn { get; set; }

    /// <summary>Что сейчас происходит: «Слышат друг друга», «Ждёт звука»… Пусто — туннель выключен.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string Status { get; set; } = "";

    public bool HasStatus => Status.Length > 0;

    public string SwitchName => $"Туннель: {Name} и Discord";

    /// <summary>Обновить из списка службы (не считается нажатием).</summary>
    public void Apply(bool isOn, string status)
    {
        applying = true;
        IsOn = isOn;
        Status = status;
        applying = false;
    }

    partial void OnIsOnChanged(bool value)
    {
        if (!applying)
            host.SetTunnel(this, value);
    }
}

/// <summary>Туннели: звонок или игра и Discord слышат друг друга.</summary>
public sealed partial class MainViewModel
{
    private readonly TunnelService tunnels;

    /// <summary>Программы, которые можно соединить с Discord.</summary>
    public ObservableCollection<TunnelItem> Tunnels { get; } = [];

    /// <summary>Громкость программ для друзей в Discord, 0–200 %.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TunnelToDiscordText))]
    public partial double TunnelToDiscord { get; set; } = 100;

    /// <summary>Громкость Discord для звонка и игры, 0–200 %.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TunnelToProgramsText))]
    public partial double TunnelToPrograms { get; set; } = 100;

    /// <summary>Подсказка о втором микрофоне: какой выбрать в программах или где его взять.</summary>
    [ObservableProperty]
    public partial string TunnelHint { get; set; } = "";

    /// <summary>Второй кабель не установлен: туннель работает только в одну сторону.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSecondCable))]
    public partial bool SecondCableMissing { get; set; }

    /// <summary>Коротко о включённых туннелях — для строки в «Доке» и «Ленте».</summary>
    [ObservableProperty]
    public partial string TunnelSummary { get; set; } = "";

    /// <summary>Включён хотя бы один туннель.</summary>
    [ObservableProperty]
    public partial bool HasOpenTunnel { get; set; }

    public bool HasSecondCable => !SecondCableMissing;

    public bool HasNoTunnels => Tunnels.Count == 0;

    public bool HasTunnels => Tunnels.Count > 0;

    public string TunnelToDiscordText => $"{TunnelToDiscord:0}%";

    public string TunnelToProgramsText => $"{TunnelToPrograms:0}%";

    /// <summary>Windows умеет отдавать звук одной программы (Windows 10 2004+); иначе карточки нет.</summary>
    public bool TunnelsSupported => TunnelService.Supported;

    /// <summary>Окно на экране — список программ обновляется; в трее работают только включённые туннели.</summary>
    public void SetWindowShown(bool shown) => tunnels.Watching = shown;

    private void InitTunnels()
    {
        suppressSettings = true;
        TunnelToDiscord = Percent(config.TunnelToDiscordLevel);
        TunnelToPrograms = Percent(config.TunnelToProgramsLevel);
        suppressSettings = false;
        tunnels.SetLevels((float)(TunnelToDiscord / 100), (float)(TunnelToPrograms / 100));
        // Берём свежий список, а не присланный: два изменения подряд могут прийти в обратном порядке
        tunnels.Changed += _ => dispatcher.TryEnqueue(() => ApplyTunnels(tunnels.Snapshot));
        tunnels.Closed += name => dispatcher.TryEnqueue(() =>
            ShowToast($"Туннель «{name}» закрыт: {TunnelService.CloseAfter.TotalMinutes:0} минут без звука.", InfoBarSeverity.Informational));
        ApplyTunnels(TunnelSnapshot.Empty);

        static double Percent(float level) => float.IsFinite(level) ? Math.Clamp(level, 0f, 2f) * 100 : 100;
    }

    internal void SetTunnel(TunnelItem item, bool on) => tunnels.SetEnabled(item.Key, on);

    [RelayCommand]
    private void OpenSecondCableSite() =>
        Process.Start(new ProcessStartInfo(SecondCable.DownloadUrl) { UseShellExecute = true });

    partial void OnTunnelToDiscordChanged(double value) => SaveTunnelLevels();

    partial void OnTunnelToProgramsChanged(double value) => SaveTunnelLevels();

    private void SaveTunnelLevels()
    {
        if (suppressSettings)
            return;
        var toDiscord = (float)Math.Clamp(TunnelToDiscord / 100, 0, 2);
        var toPrograms = (float)Math.Clamp(TunnelToPrograms / 100, 0, 2);
        tunnels.SetLevels(toDiscord, toPrograms);
        config = config with { TunnelToDiscordLevel = toDiscord, TunnelToProgramsLevel = toPrograms };
        ScheduleSave();
    }

    private void ApplyTunnels(TunnelSnapshot s)
    {
        for (var i = Tunnels.Count - 1; i >= 0; i--)
        {
            if (s.Programs.All(p => p.Key != Tunnels[i].Key))
                Tunnels.RemoveAt(i);
        }

        for (var i = 0; i < s.Programs.Count; i++)
        {
            var program = s.Programs[i];
            var at = -1;
            for (var j = 0; j < Tunnels.Count && at < 0; j++)
            {
                if (Tunnels[j].Key == program.Key)
                    at = j;
            }

            if (at < 0)
                Tunnels.Insert(at = i, new TunnelItem(this, program.Key, program.Name));
            else if (at != i)
                Tunnels.Move(at, i);
            Tunnels[i].Apply(program.Enabled, TunnelTexts.Status(program, s.SecondMic));
        }

        SecondCableMissing = s.SecondMic is null;
        TunnelHint = TunnelTexts.Hint(s);
        HasOpenTunnel = s.Programs.Any(p => p.Enabled);
        TunnelSummary = TunnelTexts.Summary(s);
        OnPropertyChanged(nameof(HasNoTunnels));
        OnPropertyChanged(nameof(HasTunnels));
    }
}
