using System.Windows;
using WinLucent.App.ViewModels;

namespace WinLucent.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        StateChanged += OnWindowStateChanged;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        _viewModel.SetWindowMinimized(WindowState == WindowState.Minimized);
    }
}
