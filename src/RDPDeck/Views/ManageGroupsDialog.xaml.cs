using System.Windows;
using System.Windows.Controls;
using RDPDeck.Core.Models;
using RDPDeck.Services;
using RDPDeck.ViewModels;

namespace RDPDeck.Views;

public partial class ManageGroupsDialog : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ThemeManager _themeManager;

    public ManageGroupsDialog(MainViewModel viewModel, ThemeManager themeManager)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));

        InitializeComponent();
        DataContext = _viewModel;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _themeManager.ApplyWindowChrome(this);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var hasSelection = GroupsListBox.SelectedItem is ConnectionGroup;
        RenameButton.IsEnabled = hasSelection;
        MoveUpButton.IsEnabled = hasSelection && GroupsListBox.SelectedIndex > 0;
        MoveDownButton.IsEnabled = hasSelection && GroupsListBox.SelectedIndex < _viewModel.Groups.Count - 1;
        DeleteButton.IsEnabled = hasSelection;
    }

    private void OnAddGroupClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var res = _viewModel.CreateGroup(NewGroupNameBox.Text);
        if (!res.Success)
        {
            ShowError(res.ErrorMessage ?? "Could not create group.");
            return;
        }

        NewGroupNameBox.Text = string.Empty;
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (GroupsListBox.SelectedItem is not ConnectionGroup group)
        {
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        var proposed = NewGroupNameBox.Text.Trim();
        if (string.IsNullOrEmpty(proposed))
        {
            NewGroupNameBox.Text = group.Name;
            NewGroupNameBox.Focus();
            NewGroupNameBox.SelectAll();
            ShowError("Edit the name in the box above, then click Rename again.");
            return;
        }

        var res = _viewModel.RenameGroup(group.Id, proposed);
        if (!res.Success)
        {
            ShowError(res.ErrorMessage ?? "Could not rename group.");
            return;
        }

        NewGroupNameBox.Text = string.Empty;
    }

    private void OnMoveUpClick(object sender, RoutedEventArgs e)
    {
        if (GroupsListBox.SelectedItem is ConnectionGroup group)
        {
            var id = group.Id;
            _viewModel.ReorderGroup(id, -1);
            GroupsListBox.SelectedItem = _viewModel.Groups.FirstOrDefault(g => g.Id == id);
        }
    }

    private void OnMoveDownClick(object sender, RoutedEventArgs e)
    {
        if (GroupsListBox.SelectedItem is ConnectionGroup group)
        {
            var id = group.Id;
            _viewModel.ReorderGroup(id, +1);
            GroupsListBox.SelectedItem = _viewModel.Groups.FirstOrDefault(g => g.Id == id);
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (GroupsListBox.SelectedItem is not ConnectionGroup group)
        {
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"Delete group '{group.Name}'?\n\nConnections in this group will not be deleted; they will become ungrouped.",
            "Delete Group",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _viewModel.DeleteGroup(group.Id);
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
