using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ExtDrive.App.ViewModels;

namespace ExtDrive.App.Views.Pages;

public partial class BrowserPage : Page
{
    private readonly BrowserPageViewModel _vm;

    public BrowserPage(BrowserPageViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        _vm.Selection = FileGrid.SelectedItems.OfType<BrowserItem>().ToList();

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FileGrid.SelectedItem is BrowserItem item && e.OriginalSource is FrameworkElement { DataContext: BrowserItem })
        {
            _vm.OpenCommand.Execute(item);
        }
    }

    private void OnGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FileGrid.SelectedItem is BrowserItem item)
        {
            _vm.OpenCommand.Execute(item);
            e.Handled = true;
        }
    }

    private void OnPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.GoToCommand.Execute(PathBox.Text);
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _vm.CanWrite ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            await _vm.ImportPathsAsync(files);
        }
    }
}
