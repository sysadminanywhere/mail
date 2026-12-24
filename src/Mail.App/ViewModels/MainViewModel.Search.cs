using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mail.App.Html;
using Mail.App.Localization;
using Mail.App.Services;
using Mail.App.Views;
using Mail.Core;
using Mail.Core.Abstractions;
using Mail.Core.Domain;
using Mail.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace Mail.App.ViewModels;

public sealed partial class MainViewModel
{
    [RelayCommand]
    private async Task SearchSenderAsync()
    {
        if (ReadingMessage is not { CanSearchSender: true } item)
            return;

        var text = MessageSearch.Parse(SearchText).Text;
        SearchText = $"from:{item.Message.FromAddress} {text}".TrimEnd();
        _appliedSearch = SearchText;
        await LoadMessagesAsync(preserveSelection: true);
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        _appliedSearch = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim();
        await LoadMessagesAsync();
    }

    [RelayCommand]
    private async Task ClearSearchAsync()
    {
        SearchText = string.Empty;
        _appliedSearch = null;
        await LoadMessagesAsync();
    }

}
