using System;
using System.Windows;
using PerforceLauncher.App.ViewModels;

namespace PerforceLauncher.App.Views;

public partial class SyncIssueWindow : Window
{
    public SyncIssueWindow(SyncIssueViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SyncIssueViewModel vm) return;
        vm.RetryRequested = true;
        Close();
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SyncIssueViewModel vm) return;
        vm.CheckRequested = true;
        Close();
    }
}
