using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Xoard.App.ViewModels;
using Xoard.Core.Config;
using Xoard.Core.Audio.Sounds;
using Xoard.Core.Hotkeys;
using Xoard.Core.Library;
using Xoard.Core.Recording;
using Xoard.Core.Shell;
using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace Xoard.App;

/// <summary>Главное окно: сетка звуков, микшер, настройки.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "Значок трея убирается в ExitAsync — единственном пути выхода из программы.")]
public sealed partial class MainWindow : Window
{
    private readonly Windows.UI.ViewManagement.UISettings uiSettings = new();
    private readonly TrayIcon tray;
    private readonly bool startedHidden;
    private bool closing;
    private bool shown;
    private bool maximizeOnShow;

    /// <param name="startHidden">Автозапуск: окно не показывать, работать в трее.</param>
    public MainWindow(bool startHidden = false)
    {
        InitializeComponent();
        startedHidden = startHidden;
        shown = !startHidden;
        Vm = new MainViewModel(DispatcherQueue);
        Vm.SetWindowShown(shown);
        Vm.RenameRequested += item => _ = RenameAsync(item);
        Vm.NamePromptRequested += prompt => _ = AskNameAsync(prompt);
        Vm.ConfirmRequested += prompt => _ = ConfirmAsync(prompt);
        Vm.HotkeyRequested += target => _ = AssignHotkeyAsync(target);
        Vm.ClipEditRequested += ShowClipEditor;
        Vm.SetupGuideRequested += () => _ = ShowSetupGuideAsync();
        Vm.AddSoundsRequested += () => _ = PickSoundsAsync();
        Vm.UpdateReadyToApply += () => _ = ExitForUpdateAsync();
        Vm.SoundsFolderChangeRequested += folder => _ = ChangeSoundsFolderAsync(folder);

        // Раскладка и настройки; цвета — из палитры (тема Windows только для стандартных мелочей)
        ShowBoard();
        SheetHost.Content = new Views.SettingsSheet(Vm);
        ApplyPaletteToWindow();
        Theme.ThemeManager.Current.Changed += ApplyPaletteToWindow;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 900;
            presenter.PreferredMinimumHeight = 600;
        }

        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Xoard.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        // Значок в трее: клик — окно, правая кнопка — меню (события приходят с потока значка)
        tray = new TrayIcon("Xoard", File.Exists(iconPath) ? iconPath : null) { MicMuted = Vm.MicMuted };
        tray.Command += (_, command) => DispatcherQueue.TryEnqueue(() => OnTrayCommand(command));

        RestorePlacement(Vm.SavedWindow);
        Vm.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.SettingsOpen):
                    ShowSettings(Vm.SettingsOpen);
                    break;
                case nameof(MainViewModel.LayoutId):
                    ShowBoard();
                    break;
                case nameof(MainViewModel.MicMuted):
                    tray.MicMuted = Vm.MicMuted;
                    break;
                case nameof(MainViewModel.StatusText):
                    tray.SetTooltip($"Xoard · {Vm.StatusText}");
                    break;
            }
        };

        AppWindow.Closing += OnClosing;

        // Запуск не ждёт показа окна: при автозапуске окно скрыто, а звук и клавиши нужны сразу
        DispatcherQueue.TryEnqueue(async () =>
        {
            await Vm.InitializeAsync();
            if (startedHidden && Vm.VbCableMissing)
                tray.ShowBalloon("Нет VB-CABLE", "Друзья не услышат звуки. Откройте Xoard — там ссылка на установку.");
        });
        Root.Loaded += (_, _) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = ShowFirstRunGuideAsync());
    }

    public MainViewModel Vm { get; }

    /// <summary>Показать ошибку (из обработчика необработанных исключений).</summary>
    public void ShowError(string message) => Vm.ShowToast(message, InfoBarSeverity.Error, sticky: true);

    private bool AnimationsOn => Vm.AnimationsEnabled && uiSettings.AnimationsEnabled;

    // ───────── палитра, настройки, уведомления ─────────

    /// <summary>Цвета заголовка окна и тема стандартных элементов — под палитру.</summary>
    private void ApplyPaletteToWindow()
    {
        var theme = Theme.ThemeManager.Current;
        Root.RequestedTheme = theme.ElementTheme;
        SetupGuide.RequestedTheme = theme.ElementTheme;
        if (!AppWindowTitleBar.IsCustomizationSupported())
            return;
        var bar = AppWindow.TitleBar;
        bar.BackgroundColor = bar.InactiveBackgroundColor = theme["Bg"];
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = theme["Bg"];
        bar.ForegroundColor = bar.ButtonForegroundColor = theme["Ink"];
        bar.InactiveForegroundColor = bar.ButtonInactiveForegroundColor = theme["Muted"];
        bar.ButtonHoverBackgroundColor = theme["Sunken"];
        bar.ButtonHoverForegroundColor = theme["Ink"];
        bar.ButtonPressedBackgroundColor = theme["Line"];
        bar.ButtonPressedForegroundColor = theme["Ink"];
    }

    /// <summary>Раскладка главного окна: Пульт, Док или Лента (меняется на лету из настроек).</summary>
    private void ShowBoard() => BoardHost.Content = Vm.LayoutId switch
    {
        "dock" => new Views.DockView(Vm),
        "stream" => new Views.StreamView(Vm),
        _ => new Views.PultView(Vm),
    };

    private void ShowSettings(bool open)
    {
        SettingsLayer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
            Views.Motion.SlideIn(SheetHost, AnimationsOn, dx: 0, dy: 14);
    }

    /// <summary>Редактор клипа поверх окна (новая запись или повтор, обрезка).</summary>
    private void ShowClipEditor(ClipDraft draft)
    {
        Vm.SettingsOpen = false;
        if (!shown)
            ShowFromTray();
        EditorHost.Content = new Views.ClipEditor(Vm, draft, () =>
        {
            EditorLayer.Visibility = Visibility.Collapsed;
            EditorHost.Content = null;
        });
        EditorLayer.Visibility = Visibility.Visible;
        Views.Motion.SlideIn(EditorHost, AnimationsOn);
    }

    private void OnScrimTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => Vm.SettingsOpen = false;

    private void OnToastTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => Vm.ToastOpen = false;

    private void OnRootKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && EditorHost.Content is Views.ClipEditor editor)
        {
            if (editor.CanCancelWithEscape)
                editor.Cancel();
            e.Handled = true;
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Escape && Vm.SettingsOpen)
        {
            Vm.SettingsOpen = false;
            e.Handled = true;
        }
    }

    /// <summary>Сменить папку звуков: выбрать (если не задана), спросить про перенос, сменить.</summary>
    private async Task ChangeSoundsFolderAsync(string? folder)
    {
        if (folder is null)
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var picked = await picker.PickSingleFolderAsync();
            if (picked is null)
                return;
            folder = picked.Path;
        }

        if (Vm.IsCurrentSoundsFolder(folder))
            return;

        var move = false;
        if (Vm.SoundCount > 0)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Theme.ThemeManager.Current.ElementTheme,
                Title = "Сменить папку звуков",
                Content = new TextBlock
                {
                    Text = $"Новая папка: {folder}\n\nПеренести туда звуки из старой папки ({Vm.SoundCount})? Клавиши звуков сохранятся.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Перенести звуки",
                SecondaryButtonText = "Только сменить папку",
                CloseButtonText = "Отмена",
                DefaultButton = ContentDialogButton.Primary,
            };
            var answer = await dialog.ShowAsync();
            if (answer == ContentDialogResult.None)
                return;
            move = answer == ContentDialogResult.Primary;
        }

        var error = await Vm.ChangeSoundsFolderAsync(folder, move);
        if (error is not null)
            Vm.ShowToast(error, InfoBarSeverity.Error);
    }

    // ───────── звуки ─────────

    private async Task PickSoundsAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
        foreach (var ext in SoundLibrary.SupportedExtensions)
            picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var files = await picker.PickMultipleFilesAsync();
        if (files is { Count: > 0 })
            Vm.Import(files.Select(f => f.Path).ToList());
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Добавить в Xoard";
            e.Handled = true;
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        e.Handled = true;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.OfType<StorageFile>().Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (paths.Count > 0)
            Vm.Import(paths);
    }

    private async Task RenameAsync(SoundItem item)
    {
        var box = new TextBox { Text = item.Name, SelectionStart = 0, SelectionLength = item.Name.Length };
        var error = new TextBlock { Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Theme.ThemeManager.Current.ElementTheme,
            Title = "Переименовать звук",
            Content = new StackPanel { Spacing = 8, Children = { box, error } },
            PrimaryButtonText = "Сохранить",
            CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var message = Vm.Rename(item, box.Text);
            if (message is not null)
            {
                error.Text = message;
                args.Cancel = true;
            }
        };
        box.TextChanged += (_, _) => error.Text = "";
        await dialog.ShowAsync();
    }

    /// <summary>Имя (новая группа, переименование группы): ошибка остаётся в окне, пока имя не подойдёт.</summary>
    private async Task AskNameAsync(NamePrompt prompt)
    {
        var box = new TextBox { Text = prompt.Initial, SelectionStart = 0, SelectionLength = prompt.Initial.Length, MinWidth = 320 };
        var error = new TextBlock { Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Theme.ThemeManager.Current.ElementTheme,
            Title = prompt.Title,
            Content = new StackPanel { Spacing = 8, Children = { box, error } },
            PrimaryButtonText = prompt.Action,
            CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var message = prompt.Apply(box.Text);
            if (message is not null)
            {
                error.Text = message;
                args.Cancel = true;
            }
        };
        box.TextChanged += (_, _) => error.Text = "";
        await dialog.ShowAsync();
    }

    private async Task ConfirmAsync(ConfirmPrompt prompt)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Theme.ThemeManager.Current.ElementTheme,
            Title = prompt.Title,
            Content = new TextBlock { Text = prompt.Text, TextWrapping = TextWrapping.Wrap, MaxWidth = 400 },
            PrimaryButtonText = prompt.Action,
            CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            prompt.Confirmed();
    }

    /// <summary>
    /// Запись сочетания: пока диалог открыт, все горячие клавиши сняты, иначе нажатие уже
    /// назначенного сочетания сработало бы вместо записи.
    /// </summary>
    private async Task AssignHotkeyAsync(HotkeyTarget target)
    {
        var current = Vm.CurrentHotkey(target);
        HotkeyGesture? captured = null;

        var shown = new TextBlock
        {
            Text = current ?? "—",
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var error = new TextBlock { Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"], TextWrapping = TextWrapping.Wrap };
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = Theme.ThemeManager.Current.ElementTheme,
            Title = target.Title,
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 360,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Нажмите сочетание клавиш, например Ctrl+Alt+1, F9 или Num5. Esc — отмена.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new Border
                    {
                        Padding = new Thickness(12),
                        CornerRadius = new CornerRadius(8),
                        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                        Child = shown,
                    },
                    error,
                },
            },
            PrimaryButtonText = "Сохранить",
            SecondaryButtonText = current is null ? "" : "Убрать клавишу",
            CloseButtonText = "Отмена",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };

        dialog.PreviewKeyDown += (_, e) =>
        {
            var key = (int)e.Key;
            if (e.Key == Windows.System.VirtualKey.Escape || HotkeyGesture.IsModifierKey(key))
                return;   // Esc закрывает диалог; одиночные модификаторы ждём дальше

            var modifiers = HotkeyModifiers.None;
            if (IsDown(Windows.System.VirtualKey.Control))
                modifiers |= HotkeyModifiers.Control;
            if (IsDown(Windows.System.VirtualKey.Menu))
                modifiers |= HotkeyModifiers.Alt;
            if (IsDown(Windows.System.VirtualKey.Shift))
                modifiers |= HotkeyModifiers.Shift;
            if (IsDown(Windows.System.VirtualKey.LeftWindows) || IsDown(Windows.System.VirtualKey.RightWindows))
                modifiers |= HotkeyModifiers.Win;

            var gesture = new HotkeyGesture(modifiers, key);
            e.Handled = true;
            if (!gesture.IsValid)
            {
                error.Text = "Эту клавишу назначить нельзя — выберите другую.";
                return;
            }

            captured = gesture;
            shown.Text = gesture.ToString();
            error.Text = "";
            dialog.IsPrimaryButtonEnabled = true;
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            var message = Vm.SetHotkey(target, captured);
            if (message is not null)
            {
                error.Text = message;
                args.Cancel = true;
            }
        };
        dialog.SecondaryButtonClick += (_, _) => Vm.SetHotkey(target, null);

        Vm.SuspendHotkeys();
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            Vm.ResumeHotkeys();
        }
    }

    private static bool IsDown(Windows.System.VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // ───────── окно ─────────

    private void RestorePlacement(WindowPlacement? placement)
    {
        if (placement is null || placement.Width < 400 || placement.Height < 300)
        {
            AppWindow.Resize(new SizeInt32(1180, 800));
            return;
        }

        // Окно должно попасть на существующий экран
        var area = DisplayArea.GetFromRect(new RectInt32(placement.X, placement.Y, placement.Width, placement.Height), DisplayAreaFallback.None);
        if (area is null)
            AppWindow.Resize(new SizeInt32(placement.Width, placement.Height));
        else
            AppWindow.MoveAndResize(new RectInt32(placement.X, placement.Y, placement.Width, placement.Height));

        // Развернуть = показать окно, поэтому для скрытого запуска — при первом показе
        if (placement.Maximized && AppWindow.Presenter is OverlappedPresenter p)
        {
            if (startedHidden)
                maximizeOnShow = true;
            else
                p.Maximize();
        }
    }

    private void RememberPlacement()
    {
        if (!AppWindow.IsVisible)
            return;
        var maximized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
        if (!maximized && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
            Vm.SetWindowPlacement(new WindowPlacement(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height, false));
        else if (maximized)
            Vm.SetWindowPlacement((Vm.SavedWindow ?? new WindowPlacement(100, 100, 1040, 720, false)) with { Maximized = true });
    }

    // ───────── трей ─────────

    private void OnTrayCommand(TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.Open:
                ShowFromTray();
                break;
            case TrayCommand.StopAll:
                Vm.StopAllCommand.Execute(null);
                break;
            case TrayCommand.ToggleMute:
                Vm.MicMuted = !Vm.MicMuted;
                break;
            case TrayCommand.Exit:
                _ = ExitAsync();
                break;
        }
    }

    /// <summary>Показать окно (из трея или по повторному запуску программы).</summary>
    public void ShowFromTray()
    {
        if (closing)
            return;
        Vm.SetWindowShown(true);
        if (!shown)
        {
            shown = true;
            Activate();
            if (maximizeOnShow && AppWindow.Presenter is OverlappedPresenter p)
                p.Maximize();
            return;
        }

        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing)
            return;
        args.Cancel = true;

        // ✕ — в трей: звук, клавиши и Claude продолжают работать
        if (Vm.CloseToTray && tray.IsAdded)
        {
            RememberPlacement();
            sender.Hide();
            Vm.SetWindowShown(false);
            if (Vm.TakeTrayHint())
                tray.ShowBalloon("Xoard работает в трее", "Звуки и клавиши доступны. Открыть — клик по значку, выход — правой кнопкой → «Выход».");
            return;
        }

        await ExitAsync();
    }

    /// <summary>Выход из программы: сохранить настройки, аккуратно остановить звук, закрыть окно.</summary>
    private async Task ExitAsync()
    {
        if (closing)
            return;
        closing = true;
        RememberPlacement();
        AppWindow.Hide();
        tray.Dispose();
        await Vm.DisposeAsync();
        RunLog.CleanExit();
        Close();
        Application.Current.Exit();
    }

    /// <summary>
    /// Обновление скачано: аккуратно остановить звук, сохранить настройки и убрать значок из трея,
    /// потом Velopack ставит новую версию и запускает её снова.
    /// </summary>
    private async Task ExitForUpdateAsync()
    {
        if (closing)
            return;
        closing = true;
        RememberPlacement();
        AppWindow.Hide();
        tray.Dispose();
        await Vm.DisposeAsync();
        RunLog.CleanExit();
        try
        {
            Vm.ApplyPendingUpdate();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CrashLog.Write("не удалось поставить обновление", ex);
        }

        Close();
        Application.Current.Exit();
    }

    // ───────── настройка VB-CABLE и Discord ─────────

    private Task ShowFirstRunGuideAsync() => Vm.TakeFirstRunGuide() ? ShowSetupGuideAsync() : Task.CompletedTask;

    private async Task ShowSetupGuideAsync()
    {
        if (closing || Root.XamlRoot is null)
            return;
        Vm.RefreshSetupChecks();
        try
        {
            await SetupGuide.ShowAsync();
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80000019))
        {
            // Уже открыт другой диалог — подсказку покажем в другой раз
        }
    }

    private void OnSetupGuideOpened(ContentDialog sender, ContentDialogOpenedEventArgs args) => Vm.SetupGuideOpen = true;

    private void OnSetupGuideClosed(ContentDialog sender, ContentDialogClosedEventArgs args) => Vm.SetupGuideOpen = false;
}
