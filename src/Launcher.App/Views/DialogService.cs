using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PerforceLauncher.App.ViewModels;
using PerforceLauncher.Core.Models;
using PerforceLauncher.Core.Services;
using PerforceLauncher.Core.VersionControl;

namespace PerforceLauncher.App.Views;

public sealed class DialogService : IDialogService
{
    private readonly IVersionControl _vcs;
    private readonly SessionKeeper? _session;
    public Window? Owner { get; set; }
    /// <summary>Автообновление (задаётся приложением); null — раздел Updates показывает только версию.</summary>
    public PerforceLauncher.App.Infrastructure.AppUpdater? Updater { get; set; }
    /// <summary>Сохранить состояние, установить скачанное обновление и перезапуститься.</summary>
    public Action? RestartToUpdate { get; set; }

    public DialogService(IVersionControl vcs, SessionKeeper? session = null)
    {
        _vcs = vcs;
        _session = session;
    }

    public ProjectProfile? EditProfile(ProjectProfile? existing)
    {
        var copy = existing?.Clone() ?? new ProjectProfile { Name = "New project" };
        var win = new ProfileEditWindow(copy, _vcs) { Owner = Owner };
        return win.ShowDialog() == true ? win.Profile : null;
    }

    public async Task<WorkspaceInfo?> PickWorkspaceAsync(ProjectProfile profile)
    {
        var win = new WorkspacePickerWindow(profile, _vcs) { Owner = Owner };
        await Task.Yield();
        return win.ShowDialog() == true ? win.Selected : null;
    }

    public (string Password, bool Remember)? PromptPassword(string message, bool rememberDefault)
    {
        var app = Application.Current;
        var box = new PasswordBox { Margin = new Thickness(0, 10, 0, 12), MinWidth = 380 };
        var remember = new CheckBox
        {
            Content = "Remember password and sign in again automatically",
            IsChecked = rememberDefault, Margin = new Thickness(0, 0, 0, 2),
        };
        var note = new TextBlock
        {
            Text = "Stored encrypted in Windows Credential Manager for your Windows account only. " +
                   "The launcher renews the Perforce session before it expires, so P4V and Unreal stay signed in too.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 380, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = (Brush)app.FindResource("TextMuted"), Margin = new Thickness(28, 0, 0, 16),
        };
        var ok = new Button { Content = "Sign In", IsDefault = true, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } };
        var panel = new StackPanel
        {
            Margin = new Thickness(20, 16, 20, 18),
            Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 380 }, box, remember, note, buttons },
        };
        var win = new Window
        {
            Title = "Sign in to Perforce", Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Owner, ResizeMode = ResizeMode.NoResize,
        };
        ok.Click += (_, _) => win.DialogResult = true;
        win.Loaded += (_, _) => box.Focus();
        (string, bool)? result = Themed(win).ShowDialog() == true && box.Password.Length > 0
            ? (box.Password, remember.IsChecked == true)
            : null;
        box.Clear();   // не держим пароль в контроле дольше необходимого
        return result;
    }

    public bool EditSettings(AppSettings settings)
    {
        var app = Application.Current;
        TextBlock Section(string title) => new()
        {
            Text = title, Style = (Style)app.FindResource("SectionLabel"), Margin = new Thickness(0, 18, 0, 8),
        };
        TextBlock Note(string text, Brush? brush = null) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, MaxWidth = 470, HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = brush ?? (Brush)app.FindResource("TextMuted"), Margin = new Thickness(28, -2, 0, 8),
        };
        CheckBox Check(string text, bool value) => new() { Content = text, IsChecked = value, Margin = new Thickness(0, 0, 0, 4) };

        // Реальное состояние автозапуска: запись могли удалить или выключить в Диспетчере задач.
        var state = AutostartState.Off;
        try { state = AutostartManager.GetState(); } catch { /* реестр недоступен — считаем выключенным */ }

        var p4 = new TextBox { Text = settings.P4Path, MinWidth = 470 };
        var p4Note = Note("Leave \"p4\" to find it in PATH.");
        p4Note.Margin = new Thickness(0, 4, 0, 10);   // подпись под полем, без отступа чекбокса
        var launch = Check("Launch at Windows sign-in", state == AutostartState.On);
        var minimized = Check("Start minimized to tray", settings.StartMinimized);
        var remind = Check("Remind about new commits at sign-in and after sleep", settings.RemindOnWake);
        var tray = Check("Close button hides the window to the tray", settings.MinimizeToTray);
        var set = Check("Run 'p4 set P4CLIENT' when switching workspace", settings.ApplyP4SetOnSwitch);

        var launchNote = state == AutostartState.DisabledInTaskManager
            ? Note("Currently turned off in Task Manager → Startup apps. Tick the box to turn it back on.", (Brush)app.FindResource("Warn"))
            : Note("Registered only for your Windows account, no admin rights needed.");
        void SyncMinimized() => minimized.IsEnabled = launch.IsChecked == true;
        launch.Checked += (_, _) => SyncMinimized();
        launch.Unchecked += (_, _) => SyncMinimized();
        SyncMinimized();

        // Сохранённые пароли (Диспетчер учётных данных Windows) и кнопка «забыть».
        var saved = _session?.SavedAccounts() ?? Array.Empty<string>();
        var savedText = new TextBlock
        {
            Text = saved.Count == 0
                ? "No saved passwords. Tick \"Remember password\" when signing in to enable automatic sign-in."
                : "Automatic sign-in: " + string.Join(", ", saved),
            TextWrapping = TextWrapping.Wrap, MaxWidth = 470, HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = (Brush)app.FindResource(saved.Count == 0 ? "TextMuted" : "TextSecondary"), Margin = new Thickness(0, 0, 0, 8),
        };
        var forget = new Button
        {
            Content = "Forget Saved Passwords", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 5, 12, 5),
            IsEnabled = saved.Count > 0,
        };
        forget.Click += (_, _) =>
        {
            if (!Confirm("Delete saved Perforce passwords from Windows Credential Manager?\n\nAutomatic sign-in stops; your current session stays until it expires.")) return;
            _session?.ForgetAll();
            savedText.Text = "No saved passwords.";
            forget.IsEnabled = false;
        };

        // Версия и обновления.
        var installed = Updater?.IsInstalled == true;
        var version = Updater?.CurrentVersion ?? "dev";
        var updateText = new TextBlock
        {
            Text = installed
                ? $"Version {version}. Updates download from GitHub and install automatically."
                : $"Version {version}, development build. Automatic updates work in the installed version.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 470, HorizontalAlignment = HorizontalAlignment.Left,
            Foreground = (Brush)app.FindResource("TextSecondary"), Margin = new Thickness(0, 0, 0, 8),
        };
        var checkUpdates = new Button { Content = "Check for Updates", Padding = new Thickness(12, 5, 12, 5), IsEnabled = installed, Margin = new Thickness(0, 0, 8, 0) };
        var restart = new Button
        {
            Content = "Restart to Update", Padding = new Thickness(12, 5, 12, 5),
            Style = (Style)app.FindResource("PrimaryButton"),
            Visibility = Updater?.ReadyVersion != null ? Visibility.Visible : Visibility.Collapsed,
        };
        if (Updater?.ReadyVersion is { } readyNow) updateText.Text = $"Version {readyNow} is downloaded and ready to install (current: {version}).";
        // Прогресс загрузки (событие из фонового потока). Показываем и уже идущую фоновую загрузку.
        void ShowProgress(string v, int percent) => updateText.Dispatcher.BeginInvoke(new Action(() =>
        {
            // Запоздавшее событие после окончания загрузки не должно затирать итоговую надпись.
            if (Updater?.DownloadingVersion != null) updateText.Text = $"Downloading version {v}… {percent}%";
        }));
        if (Updater?.DownloadingVersion is { } downloadingNow) updateText.Text = $"Downloading version {downloadingNow}… {Updater.DownloadPercent}%";
        checkUpdates.Click += async (_, _) =>
        {
            if (Updater == null) return;
            checkUpdates.IsEnabled = false;
            updateText.Text = Updater.DownloadingVersion is { } v ? $"Downloading version {v}… {Updater.DownloadPercent}%" : "Checking for updates…";
            Updater.DownloadProgress += ShowProgress;
            try
            {
                var ready = await Updater.CheckAndDownloadAsync();
                updateText.Text = ready == null
                    ? $"You're up to date (version {version})."
                    : $"Version {ready} is downloaded and ready to install (current: {version}).";
                if (ready != null) restart.Visibility = Visibility.Visible;
            }
            catch (Exception ex) { updateText.Text = "Couldn't check for updates: " + ex.Message.Split('\n')[0]; }
            finally
            {
                Updater.DownloadProgress -= ShowProgress;
                checkUpdates.IsEnabled = true;
            }
        };
        restart.Click += (_, _) => RestartToUpdate?.Invoke();
        var updateButtons = new StackPanel { Orientation = Orientation.Horizontal, Children = { checkUpdates, restart } };

        var ok = new Button { Content = "Save", IsDefault = true, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0), Children = { ok, cancel },
        };
        var panel = new StackPanel
        {
            Margin = new Thickness(20, 4, 20, 18),
            Children =
            {
                Section("STARTUP"), launch, launchNote, minimized, Note("The launcher waits in the tray and keeps checking for commits."),
                Section("NOTIFICATIONS"), remind, Note("One summary notification for all projects; works even if the launcher was already running."),
                Section("WINDOW"), tray, Note("Otherwise closing the window exits the launcher and stops checking."),
                Section("PERFORCE"), new TextBlock { Text = "Path to p4.exe", Margin = new Thickness(0, 0, 0, 6) }, p4,
                p4Note, set, Note("So P4V and Unreal Editor use the same workspace."),
                Section("SAVED SIGN-IN"), savedText, forget,
                Section("UPDATES"), updateText, updateButtons,
                buttons,
            },
        };
        var win = new Window
        {
            // На невысоких экранах (ноутбуки) настройки прокручиваются, а не обрезаются.
            Title = "Settings", SizeToContent = SizeToContent.WidthAndHeight,
            MaxHeight = SystemParameters.WorkArea.Height - 40,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Owner, ResizeMode = ResizeMode.NoResize,
        };
        ok.Click += (_, _) => win.DialogResult = true;
        if (Themed(win).ShowDialog() != true) return false;
        settings.P4Path = string.IsNullOrWhiteSpace(p4.Text) ? "p4" : p4.Text.Trim();
        settings.StartWithWindows = launch.IsChecked == true;
        settings.StartMinimized = minimized.IsChecked == true;
        settings.RemindOnWake = remind.IsChecked == true;
        settings.MinimizeToTray = tray.IsChecked == true;
        settings.ApplyP4SetOnSwitch = set.IsChecked == true;
        return true;
    }

    public string? PromptText(string title, string caption, string initial, string okText, bool requireEnglish = false)
    {
        var box = new TextBox
        {
            Text = initial, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Width = 480, Height = 160, Margin = new Thickness(0, 8, 0, 12),
        };
        var ok = new Button { Content = okText, IsDefault = false, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6),
            Style = (Style)Application.Current.FindResource("PrimaryButton") };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { ok, cancel } };

        // Перевод описания на английский (коммиты в депо пишутся на английском)
        var translateText = new TextBlock { Text = "Translate to English", VerticalAlignment = VerticalAlignment.Center };
        var translate = new Button
        {
            Padding = new Thickness(12, 6, 14, 6),
            ToolTip = "Send the description to Google Translate for English translation. If unavailable, MyMemory is used.",
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { new TextBlock { Text = "", Style = (Style)Application.Current.FindResource("Glyph"), Margin = new Thickness(0, 0, 8, 0) }, translateText },
            },
        };
        var status = new TextBlock { Foreground = (Brush)Application.Current.FindResource("Danger"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 480, Margin = new Thickness(0, -4, 0, 10), Visibility = Visibility.Collapsed };
        var bar = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(translate, Dock.Left);
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(translate);
        bar.Children.Add(buttons);

        var note = new TextBlock { Foreground = (Brush)Application.Current.FindResource("TextMuted"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
            MaxWidth = 480, Margin = new Thickness(0, -4, 0, 10), Visibility = Visibility.Collapsed,
            Text = $"Pressing {okText} sends this description to Google Translate for English translation. If unavailable, MyMemory is used." };

        var panel = new StackPanel { Margin = new Thickness(16), Children = { new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, MaxWidth = 480 }, box, note, status, bar } };
        var win = new Window
        {
            Title = title, Content = panel, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = Owner, ResizeMode = ResizeMode.NoResize,
        };

        string? original = null, translated = null;
        var replacing = false;
        void Replace(string text)
        {
            replacing = true;
            try { ReplaceText(box, text); }
            finally { replacing = false; }
        }
        void UpdateTranslateButton()
        {
            translateText.Text = translated != null ? "Restore Original" : "Translate to English";
            translate.IsEnabled = translated != null || Translator.HasCyrillic(box.Text);
            note.Visibility = requireEnglish && Translator.HasCyrillic(box.Text) && status.Visibility != Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
        }
        box.TextChanged += (_, _) =>
        {
            if (replacing) return;
            if (translated != null && box.Text != translated) { original = translated = null; }   // правят перевод — он теперь их текст
            UpdateTranslateButton();
        };
        translate.Click += async (_, _) =>
        {
            status.Visibility = Visibility.Collapsed;
            if (translated != null)
            {
                var restore = original!;
                original = translated = null;
                Replace(restore);
                UpdateTranslateButton();
                return;
            }
            var source = box.Text;
            translate.IsEnabled = false;
            translateText.Text = "Translating…";
            try
            {
                var result = await Translator.ToEnglishAsync(source);
                if (box.Text != source) return;   // пока ждали ответ, текст изменили — не затираем
                original = source;
                Replace(result);
                translated = box.Text;   // как TextBox сохранил текст (переносы строк)
            }
            catch (Exception ex)
            {
                status.Text = "Couldn't translate: " + ex.Message;
                status.Visibility = Visibility.Visible;
            }
            finally { UpdateTranslateButton(); }
        };
        UpdateTranslateButton();

        // Шаблоны и недавние описания: меню «Templates» подставляет выбранный текст в поле.
        if (DescriptionBook is { } book)
        {
            var templates = new Button
            {
                Padding = new Thickness(12, 6, 14, 6), Margin = new Thickness(8, 0, 0, 0),
                ToolTip = "Insert a recent description or a saved template",
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { new TextBlock { Text = "\uE8A5", Style = (Style)Application.Current.FindResource("Glyph"), Margin = new Thickness(0, 0, 8, 0) }, new TextBlock { Text = "Templates", VerticalAlignment = VerticalAlignment.Center } },
                },
            };
            DockPanel.SetDock(templates, Dock.Left);
            bar.Children.Insert(1, templates);

            void Insert(string text)
            {
                original = translated = null;   // подставленный текст — новый исходник, «Restore Original» к нему не относится
                Replace(text);
                UpdateTranslateButton();
                box.Focus();
            }
            string Short(string t) { var first = t.Split('\n')[0].Trim(); return (first.Length > 64 ? first[..64] + "…" : first).Replace("_", "__"); }

            templates.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = templates, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
                menu.Items.Add(new MenuItem { Header = "Recent", IsEnabled = false });
                if (book.Recent.Count == 0) menu.Items.Add(new MenuItem { Header = "(none yet)", IsEnabled = false });
                foreach (var r in book.Recent.Take(8)) { var text = r; var mi = new MenuItem { Header = Short(text), ToolTip = text }; mi.Click += (_, _) => Insert(text); menu.Items.Add(mi); }
                menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = "Templates", IsEnabled = false });
                if (book.Templates.Count == 0) menu.Items.Add(new MenuItem { Header = "(no templates)", IsEnabled = false });
                foreach (var t in book.Templates.ToList()) { var tpl = t; var mi = new MenuItem { Header = tpl.Name.Replace("_", "__"), ToolTip = tpl.Text }; mi.Click += (_, _) => Insert(tpl.Text); menu.Items.Add(mi); }
                menu.Items.Add(new Separator());
                var save = new MenuItem { Header = "Save Current Text as Template…", IsEnabled = box.Text.Trim().Length > 0 };
                save.Click += (_, _) =>
                {
                    var name = PromptText("Save template", "Template name:", Short(box.Text), "Save");
                    if (!string.IsNullOrWhiteSpace(name)) book.SaveTemplate(name.Trim(), box.Text);
                };
                menu.Items.Add(save);
                if (book.Templates.Count > 0)
                {
                    var del = new MenuItem { Header = "Delete Template" };
                    foreach (var t in book.Templates.ToList()) { var n = t.Name; var mi = new MenuItem { Header = n.Replace("_", "__") }; mi.Click += (_, _) => book.DeleteTemplate(n); del.Items.Add(mi); }
                    menu.Items.Add(del);
                }
                menu.IsOpen = true;
            };
        }

        ok.Click += async (_, _) =>
        {
            if (!requireEnglish || !Translator.HasCyrillic(box.Text)) { win.DialogResult = true; return; }

            // Коммит должен уйти с английским описанием: сначала переводим (результат виден в поле), потом закрываем.
            var source = box.Text;
            var okContent = ok.Content;
            status.Visibility = Visibility.Collapsed;
            ok.IsEnabled = translate.IsEnabled = box.IsEnabled = false;
            ok.Content = "Translating…";
            try
            {
                var result = await Translator.ToEnglishAsync(source);
                if (!win.IsVisible) return;   // пока переводили, окно закрыли (Esc)
                original = source;
                Replace(result);
                translated = box.Text;
                if (Translator.HasCyrillic(result))
                {
                    status.Text = "Some words were not translated. Edit them to English and press " + okText + " again.";
                    status.Visibility = Visibility.Visible;
                    return;
                }
                await Task.Delay(600);   // показать перевод перед закрытием
                if (win.IsVisible) win.DialogResult = true;
            }
            catch (Exception ex)
            {
                status.Text = $"Couldn't translate: {ex.Message} Write the description in English or try again.";
                status.Visibility = Visibility.Visible;
            }
            finally
            {
                if (win.IsVisible)
                {
                    ok.Content = okContent;
                    ok.IsEnabled = box.IsEnabled = true;
                    UpdateTranslateButton();
                    box.Focus();
                }
            }
        };
        win.Loaded += (_, _) => { box.Focus(); box.CaretIndex = box.Text.Length; };
        return Themed(win).ShowDialog() == true ? box.Text : null;
    }

    /// <summary>Заменить текст так, чтобы работал Ctrl+Z (присваивание Text сбрасывает историю отмены).</summary>
    private static void ReplaceText(TextBox box, string text)
    {
        box.SelectAll();
        box.SelectedText = text;
        box.CaretIndex = box.Text.Length;
        box.Focus();
    }

    /// <summary>Окна, собранные в коде, получают общий стиль (тёмный фон/текст) и иконку приложения.</summary>
    private static Window Themed(Window w)
    {
        w.Style = (Style)Application.Current.FindResource("AppWindow");
        // Первая кнопка нижней панели (Login/Save/Submit) — основная, с акцентом.
        var content = w.Content is ScrollViewer sv ? sv.Content : w.Content;
        if (content is StackPanel root && root.Children.OfType<StackPanel>().LastOrDefault() is { } bar
            && bar.Children.OfType<Button>().FirstOrDefault() is { } ok)
            ok.Style = (Style)Application.Current.FindResource("PrimaryButton");
        w.Icon = new System.Windows.Media.Imaging.BitmapImage(new System.Uri("pack://application:,,,/PerforceLauncher;component/Assets/app.ico"));
        return w;
    }

    public PerforceLauncher.App.Infrastructure.DescriptionBook? DescriptionBook { get; set; }

    /// <summary>Окно инструмента по типу его view model; без видимого главного окна (трей) центрируется на экране.</summary>
    public void ShowDialog(object viewModel)
    {
        Window win = viewModel switch
        {
            FileHistoryViewModel v => new FileHistoryWindow(v),
            ShelvesViewModel v => new ShelvesWindow(v),
            LabelsViewModel v => new LabelsWindow(v),
            CleanupViewModel v => new CleanupWindow(v),
            BuildIssuesViewModel v => new BuildIssuesWindow(v),
            SyncIssueViewModel v => new SyncIssueWindow(v),
            ReviewPrompt v => new ReviewWindow(v),
            WorkspaceCheckViewModel v => new WorkspaceCheckWindow(v),
            _ => throw new ArgumentException("Unknown tool window: " + viewModel.GetType().Name),
        };
        if (viewModel is ReviewPrompt && Application.Current.Windows.OfType<Window>().FirstOrDefault(w =>
                w.IsActive && w is WorkspaceCheckWindow or CleanupWindow) is { } check)
            win.Owner = check;
        else if (Owner is { IsVisible: true } owner) win.Owner = owner;
        else win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // Окно очистки считает размеры в фоне после показа.
        if (viewModel is CleanupViewModel cleanup) win.Loaded += async (_, _) => await cleanup.ScanAsync();
        win.ShowDialog();
    }

    public void ShowResolve(ResolveViewModel vm)
    {
        var win = new ResolveWindow(vm);
        if (Owner is { IsVisible: true } owner) win.Owner = owner;
        else win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        win.ShowDialog();
    }

    public int Choose(string title, string message, params string[] buttons)
    {
        var choice = -1;
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var panel = new StackPanel
        {
            Margin = new Thickness(18),
            Children =
            {
                new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) },
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 460, Margin = new Thickness(0, 0, 0, 18) },
                bar,
            },
        };
        // Окно лаунчера может быть скрыто в трей (запуск из меню трея): тогда диалог сам по центру экрана и поверх всех.
        var owner = Owner is { IsVisible: true } o ? o : null;
        var win = new Window
        {
            Title = "Perforce Launcher", Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            Owner = owner, ShowInTaskbar = owner == null, Topmost = owner == null,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
        };
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var b = new Button
            {
                Content = buttons[i], Padding = new Thickness(14, 6, 14, 6), MinWidth = 90,
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0), IsCancel = i == buttons.Length - 1,
            };
            b.Click += (_, _) => { choice = index; win.DialogResult = true; };
            bar.Children.Add(b);
        }
        win.Loaded += (_, _) => { win.Activate(); (bar.Children[0] as Button)?.Focus(); };
        Themed(win).ShowDialog();
        return choice;
    }

    public bool Confirm(string message) =>
        // Кнопка по умолчанию — «No»: случайный Enter не должен подтверждать revert/submit.
        MessageBox.Show(Owner!, message, "Perforce Launcher", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    public void Error(string message) =>
        MessageBox.Show(Owner!, message, "Perforce Launcher", MessageBoxButton.OK, MessageBoxImage.Warning);
}
