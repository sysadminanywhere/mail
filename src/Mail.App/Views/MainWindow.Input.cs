using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mail.App.Localization;
using Mail.App.ViewModels;
using Mail.Core.Domain;

namespace Mail.App.Views;

public partial class MainWindow
{
    private PointerPressedEventArgs? _press;
    private Point _origin;
    private MessageListItem? _dragged;
    private string? _dragToken;

    private void ConfigureMessageInput()
    {
        AddHandler(KeyDownEvent, OnMailKey, RoutingStrategies.Tunnel);
        MessageList.ContextRequested += OnMessageMenu;
        MessageList.AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);
        MessageList.AddHandler(PointerMovedEvent, OnRowMoved, RoutingStrategies.Tunnel);
        MessageList.AddHandler(PointerReleasedEvent, (_, _) => _press = null, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(FolderList, true);
        DragDrop.AddDragOverHandler(FolderList, OnFolderDragOver);
        DragDrop.AddDragLeaveHandler(FolderList, OnFolderDragLeave);
        DragDrop.AddDropHandler(FolderList, OnFolderDrop);
    }

    private void OnMailKey(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm || e.Handled) return;
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var control = e.KeyModifiers == command;
        if (control && e.Key == Key.F)
        {
            MailSearch.Focus();
            MailSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (control && e.Key == Key.N)
        {
            vm.ComposeCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors().Any(v => v is TextBox or ComboBox))
            return;

        var symbol = e.KeySymbol;
        if (e.KeyModifiers == KeyModifiers.None &&
            (symbol == "/" || e.Key == Key.OemQuestion))
        {
            MailSearch.Focus();
            MailSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.KeyModifiers == KeyModifiers.Shift &&
            (symbol == "?" || symbol is null && (e.Key == Key.OemQuestion || e.Key == Key.D7)))
        {
            _ = ShowShortcutsAsync();
            e.Handled = true;
            return;
        }

        if (vm.ChangingSelection) return;
        if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None) vm.RefreshCommand.Execute(null);
        else if (control && e.Key == Key.Z && vm.CanUndoMessageAction) vm.UndoMessageActionCommand.Execute(null);
        else if (control && e.Key == Key.A && MessageList.IsKeyboardFocusWithin)
        {
            if (!vm.IsSelecting) vm.StartSelectionCommand.Execute(null);
            if (!vm.AllChecked) vm.CheckAllCommand.Execute(null);
        }
        else if (vm.IsSelecting)
        {
            if (e.Key == Key.Escape) vm.EndSelectionCommand.Execute(null);
            else if (e.Key == Key.Delete && vm.HasCheckedMessages && e.KeyModifiers == KeyModifiers.None)
                vm.MoveSelectionCommand.Execute(FolderRole.Trash);
            else return;
        }
        else if (vm.ReadingMessage is not null)
        {
            if (e.Key == Key.R && e.KeyModifiers == KeyModifiers.None) vm.ReplyCommand.Execute(null);
            else if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.None) vm.ReplyAllCommand.Execute(null);
            else if (e.Key == Key.S && e.KeyModifiers == KeyModifiers.None) vm.ToggleFlagCommand.Execute(vm.ReadingMessage);
            else if (e.Key == Key.E && e.KeyModifiers == KeyModifiers.None) vm.ArchiveMessageCommand.Execute(null);
            else if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.None) vm.ToggleReadCommand.Execute(null);
            else if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.None) vm.ForwardCommand.Execute(null);
            else if (e.Key == Key.J && e.KeyModifiers == KeyModifiers.None) vm.ReadNewerMessageCommand.Execute(null);
            else if (e.Key == Key.K && e.KeyModifiers == KeyModifiers.None) vm.ReadOlderMessageCommand.Execute(null);
            else if (control && e.Key == Key.R) vm.ReplyCommand.Execute(null);
            else if (e.KeyModifiers == (command | KeyModifiers.Shift) && e.Key == Key.R) vm.ReplyAllCommand.Execute(null);
            else if (control && e.Key == Key.M) vm.MoveMessageCommand.Execute(null);
            else if ((control && e.Key is Key.Add or Key.OemPlus) ||
                     (e.KeyModifiers == (command | KeyModifiers.Shift) && e.Key == Key.OemPlus)) vm.ZoomInCommand.Execute(null);
            else if (control && e.Key is Key.Subtract or Key.OemMinus) vm.ZoomOutCommand.Execute(null);
            else if (control && e.Key == Key.D0) vm.ResetZoomCommand.Execute(null);
            else if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
                vm.DeleteMessageCommand.Execute(vm.ReadingMessage);
            else return;
        }
        else if (vm.SelectedMessage is not null)
        {
            if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.None)
                vm.ToggleReadCommand.Execute(vm.SelectedMessage);
            else return;
        }
        else return;
        e.Handled = true;
    }

    private void OnMessageMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (DataContext is not MainViewModel { IsSelecting: false, ChangingSelection: false } vm) return;
        var row = (e.Source as Control)?.DataContext as MessageListItem;
        if (row is null && !e.TryGetPosition(MessageList, out _)) row = vm.SelectedMessage;
        if (row is null) return;
        var item = row == vm.SelectedMessage ? vm.ReadingMessage ?? row : row;
        var menu = new ContextMenu();
        void Add(string key, Action action)
        {
            var entry = new MenuItem { Header = LocalizationService.Instance[key] };
            entry.Click += (_, _) => action();
            menu.Items.Add(entry);
        }
        Add(item.IsUnread ? "MarkRead" : "MarkUnread", () => vm.ToggleReadCommand.Execute(item));
        Add(item.IsFlagged ? "Unflag" : "Flag", () => vm.ToggleFlagCommand.Execute(item));
        menu.Items.Add(new Separator());
        Add("MoveMessage", () => _ = vm.ChooseFolderAsync(item));
        if (item.Folder.Role != FolderRole.Archive)
            Add("ArchiveMessage", () => _ = vm.MoveToSpecialFolderAsync(item, FolderRole.Archive, "NoArchiveFolder"));
        Add("Delete", () => vm.DeleteMessageCommand.Execute(item));
        e.Handled = true;
        menu.Open(MessageList);
    }

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        _press = null;
        if (e.GetCurrentPoint(MessageList).Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            // Keep the reading pane unchanged when opening another row's menu.
            e.Handled = true;
            return;
        }
        if (DataContext is not MainViewModel { ChangingSelection: false } vm ||
            e.Source is not Control { DataContext: MessageListItem row } control ||
            control.GetSelfAndVisualAncestors().Any(v => v is Button) ||
            e.GetCurrentPoint(MessageList).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (vm.IsSelecting || extend || e.KeyModifiers.HasFlag(command))
        {
            vm.StartSelectionCommand.Execute(null);
            if (extend) vm.CheckRangeCommand.Execute(row);
            else vm.CheckRowCommand.Execute(row);
            MessageList.Focus();
            e.Handled = true;
            return;
        }

        _origin = e.GetPosition(MessageList);
        _press = e;
    }

    private async void OnRowMoved(object? sender, PointerEventArgs e)
    {
        if (_press is not { Source: Control { DataContext: MessageListItem row } } press ||
            !e.GetCurrentPoint(MessageList).Properties.IsLeftButtonPressed ||
            ((Vector)(e.GetPosition(MessageList) - _origin)).Length < 6 || _dragged is not null) return;
        _press = null;
        _dragged = DataContext is MainViewModel vm && vm.SelectedMessage == row
            ? vm.ReadingMessage ?? row : row;
        _dragToken = Guid.NewGuid().ToString("N");
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(_dragToken));
            await DragDrop.DoDragDropAsync(press, data, DragDropEffects.Move);
        }
        finally
        {
            _dragged = null;
            _dragToken = null;
        }
    }

    private MailFolder? DropTarget(DragEventArgs e)
    {
        if (_dragged is null || _dragToken is null || e.DataTransfer.TryGetText() != _dragToken ||
            e.Source is not Control { DataContext: SidebarItem { Folder: { } target } } ||
            target.AccountId != _dragged.Account.Id || target.Id == _dragged.Folder.Id) return null;
        return target;
    }

    private void ClearDragOver(MainViewModel vm)
    {
        foreach (var item in vm.SidebarItems.OfType<SidebarItem>())
            item.IsDragOver = false;
    }

    private void OnFolderDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        ClearDragOver(vm);
        var folder = DropTarget(e);
        if (folder is null)
        {
            e.DragEffects = DragDropEffects.None;
        }
        else
        {
            vm.SidebarItems.OfType<SidebarItem>()
                .FirstOrDefault(item => item.Folder?.Id == folder.Id)?.IsDragOver = true;
            e.DragEffects = DragDropEffects.Move;
        }
        e.Handled = true;
    }

    private void OnFolderDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            ClearDragOver(vm);
        e.Handled = true;
    }

    private async void OnFolderDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        ClearDragOver(vm);
        if (_dragged is not { } item || DropTarget(e) is not { } folder)
            return;
        e.Handled = true;
        e.DragEffects = DragDropEffects.Move;
        await vm.MoveToFolderAsync(item, folder);
    }
}
