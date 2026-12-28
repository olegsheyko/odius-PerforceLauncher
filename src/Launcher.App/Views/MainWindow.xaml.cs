using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using PerforceLauncher.App.ViewModels;
using PerforceLauncher.Core.Models;
using PerforceLauncher.Core.Services;

namespace PerforceLauncher.App.Views;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm, AppSettings settings, SettingsStore store)
    {
        _vm = vm;
        _settings = settings;
        _store = store;

        InitializeComponent();
        DataContext = vm;

        RootGrid.SizeChanged += (_, e) => LogPanel.Height = Math.Clamp(e.NewSize.Height * 0.2 - 40, 88, 160);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Selected))
            {
                _showFoldedMap = false;
                HeaderScroll.ScrollToTop();
            }
            if (e.PropertyName is nameof(MainViewModel.Selected) or nameof(MainViewModel.ShowActivity))
                UpdateActivityLayout();
        };

        // Pending-файлы группируются по changelist'ам (порядок групп = порядок элементов).
        CollectionViewSource.GetDefaultView(vm.PendingFiles).GroupDescriptions.Add(new PropertyGroupDescription(nameof(PendingFileViewModel.Header)));
        vm.PendingSelectionRestored += rows =>
        {
            PendingList.SelectedItems.Clear();
            foreach (var row in rows) PendingList.SelectedItems.Add(row);
        };
        Activated += (_, _) => _vm.OnWindowActivated();
        vm.IsWindowShown = () => IsVisible && WindowState != WindowState.Minimized;
        StateChanged += (_, _) => UpdateMaximizedLayout();
        SourceInitialized += (_, _) => ApplyDwmStyle();
        RestorePlacement();
    }

    // ---------- своя шапка окна ----------

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>С WindowChrome развёрнутое окно выходит за экран на ширину рамки — компенсируем отступом.</summary>
    private void UpdateMaximizedLayout()
    {
        var max = WindowState == WindowState.Maximized;
        RootGrid.Margin = max ? new Thickness(7) : new Thickness(0);
        MaxButton.Content = max ? "" : "";
        MaxButton.ToolTip = max ? "Restore" : "Maximize";
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Тёмная рамка, скруглённые углы Windows 11 и тонкая граница в цвет карточек.</summary>
    private void ApplyDwmStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int on = 1, round = 2, border = 0x00282323;   // COLORREF: 0x00BBGGRR
        DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));      // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));   // DWMWA_WINDOW_CORNER_PREFERENCE = round
        DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));  // DWMWA_BORDER_COLOR (на Windows 10 игнорируется)
    }

    // ---------- положение окна ----------

    private void RestorePlacement()
    {
        var p = _settings.Window;
        if (p == null || p.Width < MinWidth || p.Height < MinHeight) return;
        // Монитор могли отключить: восстанавливаем, только если окно попадает на текущий рабочий стол.
        var visible = p.Left + 100 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth
                      && p.Top + 50 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight
                      && p.Left + p.Width - 100 > SystemParameters.VirtualScreenLeft
                      && p.Top > SystemParameters.VirtualScreenTop - 20;
        if (!visible) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = p.Left; Top = p.Top; Width = p.Width; Height = p.Height;
        if (p.Maximized) WindowState = WindowState.Maximized;
    }

    public void SavePlacement()
    {
        if (!IsLoaded) return;
        var b = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (b.IsEmpty || b.Width <= 0) return;
        _settings.Window = new WindowPlacement
        {
            Left = b.Left, Top = b.Top, Width = b.Width, Height = b.Height,
            Maximized = WindowState == WindowState.Maximized,
        };
        try { _store.Save(_settings); } catch { /* не критично */ }
    }

    // ---------- компоновка ----------

    private void ProjectArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Резерв для вкладок, панели действий, заголовка CL и хотя бы одной строки файла.
        HeaderScroll.MaxHeight = Math.Max(0, e.NewSize.Height - 282);
        var compact = e.NewSize.Height < 560;
        ProjectAvatar.Width = ProjectAvatar.Height = compact ? 38 : 54;
        ProjectName.FontSize = compact ? 18 : 26;
        ProjectTitle.MaxWidth = compact ? 270 : double.PositiveInfinity;
        DockPanel.SetDock(ProjectTitle, compact ? Dock.Left : Dock.Top);
        WorkspaceLine.Margin = compact ? new Thickness(12, 0, 0, 0) : new Thickness(-6, 4, 0, 0);
        StatusCard.Margin = LaunchActions.Margin = new Thickness(0, compact ? 8 : 16, 0, 0);
        StatusBody.Margin = compact ? new Thickness(12, 6, 12, 6) : new Thickness(18, 14, 18, 14);
        ActionButtons.MinHeight = compact ? 42 : 54;
        LaunchButton.MinWidth = e.NewSize.Width < 850 ? 168 : 218;
        UpdateActivityLayout();
    }

    private void StatusCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var narrow = e.NewSize.Width < 900;
        DockPanel.SetDock(Summary, narrow ? Dock.Bottom : Dock.Right);
        Summary.BorderThickness = narrow ? new Thickness(0, 1, 0, 0) : new Thickness(1, 0, 0, 0);
    }

    private void PendingPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 925;
        PendingExtra.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        PendingMore.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        PendingAlerts.MaxHeight = Math.Max(44, e.NewSize.Height - 162);
    }

    private bool _autoFoldMap;
    private bool _showFoldedMap;

    private void ProjectOverview_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateActivityLayout();

    private void UpdateActivityLayout()
    {
        // Учитываем реальную высоту подсказок и кнопок. Автосворачивание не меняет ShowActivity.
        var fold = ProjectOverview.ActualHeight + 164 > HeaderScroll.MaxHeight;
        if (_autoFoldMap != fold) _showFoldedMap = false;
        _autoFoldMap = fold;
        var expanded = _vm.ShowActivity && (!fold || _showFoldedMap);
        var inCaption = ProjectOverview.ActualHeight + 54 > HeaderScroll.MaxHeight;
        CompactActivityButton.Visibility = inCaption && _vm.HasSelection ? Visibility.Visible : Visibility.Collapsed;
        ActivityCard.Visibility = inCaption && !expanded ? Visibility.Collapsed : Visibility.Visible;
        ActivityBody.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ActivityToggle.Content = expanded ? "\uE70E" : "\uE70D";
    }

    private void ActivityToggle_Click(object sender, RoutedEventArgs e)
    {
        var command = _vm.ToggleActivityCommand;
        if (!command.CanExecute(null)) return;
        if (_autoFoldMap) _showFoldedMap = ActivityBody.Visibility != Visibility.Visible;
        if (!_autoFoldMap || !_vm.ShowActivity) command.Execute(null);
        UpdateActivityLayout();
        if (ActivityBody.Visibility == Visibility.Visible) HeaderScroll.ScrollToEnd();
        else HeaderScroll.ScrollToTop();
    }

    // ---------- меню и списки ----------

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void LogBox_TextChanged(object sender, TextChangedEventArgs e) => LogBox.ScrollToEnd();

    /// <summary>История грузится лениво: только когда вкладку History открыли. SelectionChanged внутренних таблиц сюда тоже всплывает.</summary>
    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
        _vm.SetHistoryTabActive(ReferenceEquals(MainTabs.SelectedItem, HistoryTab));
        _vm.SetCheckoutTabActive(ReferenceEquals(MainTabs.SelectedItem, CheckoutTab));
    }

    /// <summary>Клик по заголовку changelist'а: выбрать его целиком (выделение файлов снимается).</summary>
    private void ChangelistHeader_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not { } tag) return;
        PendingList.UnselectAll();
        _vm.SelectChangelist(System.Convert.ToInt64(tag));
    }

    /// <summary>Меню «⋯» в заголовке changelist'а.</summary>
    private void ChangelistMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ChangelistHeaderViewModel header } button) return;
        PendingList.UnselectAll();
        _vm.SelectChangelist(header.Id);

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        void Add(string text, System.Windows.Input.ICommand command, bool enabled = true)
        {
            menu.Items.Add(new MenuItem { Header = text, IsEnabled = enabled, Command = command, CommandParameter = header.Id });
        }
        if (header.CanSubmit) Add("Submit…", _vm.SubmitChangelistCommand);
        if (!header.IsDefault) Add("Edit Description…", _vm.EditChangelistCommand);
        if (header.FileCount > 0) Add("Shelve Files…", _vm.ShelveChangelistCommand);
        if (header.FileCount > 0) Add("Revert All Files…", _vm.RevertChangelistCommand);
        if (!header.IsDefault)
        {
            Add("Delete Changelist", _vm.DeleteChangelistByIdCommand, enabled: header.FileCount == 0);
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Copy CL Number", Command = _vm.CopyCommand, CommandParameter = header.Id.ToString() });
        }
        menu.IsOpen = true;
    }

    private void PendingList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _vm.SelectedPending = PendingList.SelectedItems.Cast<PendingFileViewModel>().ToList();

    /// <summary>Меню «Move To»: default, существующие pending CL и «New changelist...».</summary>
    private void MoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanMoveFiles) return;
        var files = _vm.MoveSource();
        if (files.Count == 0) return;
        var menu = new ContextMenu { PlacementTarget = MoveButton, Placement = PlacementMode.Bottom };
        // Сразу видно, что именно переносится: выделенные файлы или весь выбранный changelist.
        menu.Items.Add(new MenuItem { Header = files.Count == 1 ? "Move 1 file to:" : $"Move {files.Count} files to:", IsEnabled = false });
        var from = files.Select(f => f.Change).Distinct().ToList();
        foreach (var cl in _vm.Changelists)
        {
            if (from.Count == 1 && from[0] == cl.Id) continue;   // файлы уже там
            var first = cl.Description.Split('\n')[0].Trim();
            var header = cl.IsDefault ? "Default changelist" : $"CL {cl.Id}: {first}";
            menu.Items.Add(new MenuItem { Header = header.Replace("_", "__"), Command = _vm.MoveToCommand, CommandParameter = cl.Id });
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "New Changelist…", Command = _vm.MoveToCommand, CommandParameter = -1L });
        menu.IsOpen = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SavePlacement();
        // Крестик прячет окно в трей, чтобы фоновая проверка коммитов продолжала работать.
        if (_settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (_vm.IsBusy)
        {
            e.Cancel = true;
            _vm.NotifyBusyOnExit();
            return;
        }
        base.OnClosing(e);
        Application.Current.Shutdown();
    }
}
