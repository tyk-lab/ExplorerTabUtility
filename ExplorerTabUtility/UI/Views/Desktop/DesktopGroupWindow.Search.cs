using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ExplorerTabUtility.UI.Views.Desktop;

public partial class DesktopGroupWindow
{
    private void SearchButton_Click(object sender, RoutedEventArgs e) => ShowSearch();

    private void CloseSearchButton_Click(object sender, RoutedEventArgs e) => CloseSearch();

    private void ShowSearch()
    {
        _titleClickTimer.Stop();
        if (Group.IsCollapsed)
            SetCollapsed(false);

        SearchBar.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            // Let a context menu close before taking keyboard focus.
            if (_closed || SearchBar.Visibility != Visibility.Visible)
                return;

            Activate();
            SearchBox.Focus();
        }));
    }

    private void CloseSearch()
    {
        if (SearchBar.Visibility != Visibility.Visible)
            return;

        SearchBox.Clear();
        SearchBar.Visibility = Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(((TextBox)sender).Text))
            ApplySearch();
        else
        {
            _searchTimer.Stop();
            _searchTimer.Start();
        }
    }

    private void ApplySearch()
    {
        _searchTimer.Stop();
        _viewModel.SetSearch(SearchBox.Text);
        if (Tiles?.Template?.FindName("ResultsScrollViewer", Tiles) is ScrollViewer scroll)
            scroll.ScrollToTop();
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_editingTitle && (e.OriginalSource is not Visual source
            || (source != TitleEditor && !TitleEditor.IsAncestorOf(source))))
            CommitTitleEdit();

        // A deliberate click gives the desktop group keyboard focus without activating it on show.
        if (e.ChangedButton == MouseButton.Left && !IsActive)
            Activate();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            ShowSearch();
        }
        else if (e.Key == Key.Escape && !_editingTitle && SearchBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CloseSearch();
        }
        else if (e.Key == Key.Enter && SearchBox.IsKeyboardFocused)
        {
            e.Handled = true;
            if (_searchTimer.IsEnabled)
                ApplySearch();
            if (_viewModel.FirstVisibleItem is { } item)
                OpenPath(item.Path);
        }
    }
}
