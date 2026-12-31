using System.Collections.Generic;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using ClassIsland.Core;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Plugin;
using ClassIsland.Core.Models.XamlTheme;
using ClassIsland.Services;
using ClassIsland.ViewModels.SettingsPages;
using CommunityToolkit.Mvvm.Input;
using ClassIsland.Core.Controls;
using ClassIsland.Core.Enums;
using ClassIsland.Core.Helpers.UI;
using ClassIsland.Platforms.Abstraction;
using ClassIsland.Shared;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Data;
using ReactiveUI;

namespace ClassIsland.Views.SettingPages;

/// <summary>
/// ThemesSettingsPage.xaml 的交互逻辑
/// </summary>
[FullWidthPage]
[SettingsPageInfo("classisland.themes", "主题", "\ue6af", "\ue6ae")]
public partial class ThemesSettingsPage : SettingsPageBase
{
    private bool _isChangingThemeEnabled;
    private IDisposable? marketExceptionSubscription;
    private int marketExceptionEpoch;

    public ThemesSettingsViewModel ViewModel { get; } = IAppHost.GetService<ThemesSettingsViewModel>();

    public ThemesSettingsPage()
    {

        InitializeComponent();
        DataContext = this;
        Loaded += ThemesSettingsPage_OnLoaded;
        Unloaded += ThemesSettingsPage_OnUnloaded;
    }

    private void ThemesSettingsPage_OnLoaded(object? sender, RoutedEventArgs e)
    {
        marketExceptionSubscription?.Dispose();
        var epoch = ++marketExceptionEpoch;
        var market = ViewModel.PluginMarketService;
        marketExceptionSubscription = market.ObservableForProperty(x => x.Exception).Subscribe(_ =>
        {
            var exception = market.Exception;
            if (exception is null) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (epoch == marketExceptionEpoch && marketExceptionSubscription is not null
                    && ReferenceEquals(market.Exception, exception))
                    this.ShowErrorToast("无法刷新市场", exception);
            });
        });
    }

    private void ThemesSettingsPage_OnUnloaded(object? sender, RoutedEventArgs e)
    {
        ++marketExceptionEpoch;
        marketExceptionSubscription?.Dispose();
        marketExceptionSubscription = null;
    }

    private void ButtonLoadThemes_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.XamlThemeService.LoadThemeSource();
        ViewModel.XamlThemeService.LoadAllThemes();
        ViewModel.UpdateMergedThemes();
    }

    [RelayCommand]
    private void OpenFolder(ThemeInfo info)
    {
        ClassIsland.Helpers.ShellFolderHelper.OpenDirectory(info.Path);
    }

    [RelayCommand]
    private void ShowErrors(ThemeInfo info)
    {
        OpenDrawer("ErrorInfoDrawer", dataContext: info.Error?.ToString());
    }

    private void ButtonOpenThemeFolder_OnClick(object sender, RoutedEventArgs e)
    {
        ClassIsland.Helpers.ShellFolderHelper.OpenDirectory(ClassIsland.Services.XamlThemeService.ThemesPath);
    }

    private void ListBoxCategory_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ViewModel.UpdateMergedThemes();
    }

    private void ButtonRestart_OnClick(object sender, RoutedEventArgs e)
    {
        RequestRestart();
    }

    [RelayCommand]
    private void InstallTheme(string id)
    {
        ViewModel.XamlThemeService.RequestDownloadTheme(id);
    }

    private async void ButtonBase_OnClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.PluginMarketService.RefreshPluginSourceAsync();
        ViewModel.UpdateMergedThemes();
    }
    

    [RelayCommand]
    private void UninstallTheme(ThemeInfo info)
    {
        info.IsUninstalling = true;
        RequestRestart();
    }

    [RelayCommand]
    private void UndoUninstallTheme(ThemeInfo info)
    {
        info.IsUninstalling = false;
    }

    [RelayCommand]
    private async Task PackageThemeCommand(ThemeInfo? info)
    {
        if (info == null)
            return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null)
        {
            return;
        }
        PopupHelper.DisableAllPopups();
        var file = await PlatformServices.FilePickerService
            .SaveFilePickerAsync(new FilePickerSaveOptions()
            {
                SuggestedFileName = info.Manifest.Id + ".zip",
                Title = "打包主题",
                FileTypeChoices = [
                    new FilePickerFileType("ClassIsland 主题包")
                    {
                        Patterns = ["*.zip"]
                    }
                ]
            }, topLevel);
        PopupHelper.RestoreAllPopups();
        if (file == null)
            return;
        try
        {
            await ViewModel.XamlThemeService.PackageThemeAsync(info.Manifest.Id, file);
            Process.Start(new ProcessStartInfo()
            {
                FileName = Path.GetDirectoryName(file) ?? "",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            this.ShowErrorToast($"无法打包主题 {info.Manifest.Id}", ex);
        }
    }

    private void ButtonAgreeAgreement_OnClick(object sender, RoutedEventArgs e)
    {
        ViewModel.SettingsService.Settings.IsThemeWarningVisible = false;
    }

    private async void ToggleButtonIsThemeEnabled_OnIsCheckedChanged(object? sender, RoutedEventArgs e)
    {
        if (_isChangingThemeEnabled)
            return;
        if (sender is not ToggleSwitch { DataContext: KeyValuePair<string, ThemeInfo> kvp } switcher)
        {
            return;
        }

        var isEnabled = ViewModel.XamlThemeService.EnabledThemes.Contains(kvp.Key);
        var requested = switcher.IsChecked == true;
        if (requested == isEnabled)
            return;

        _isChangingThemeEnabled = true;
        try
        {
            var result = await ViewModel.XamlThemeService.SetThemeEnabledAsync(kvp.Key, requested);
            var reloaded = result.Status is XamlThemeChangeStatus.Applied
                or XamlThemeChangeStatus.RolledBack
                or XamlThemeChangeStatus.FallbackApplied
                or XamlThemeChangeStatus.Failed
                or XamlThemeChangeStatus.PreferenceSaved;

            var actual = ViewModel.XamlThemeService.EnabledThemes.Contains(kvp.Key);
            if ((switcher.IsChecked == true) != actual)
                switcher.IsChecked = actual;
            if (reloaded)
                ViewModel.UpdateMergedThemes();

            if (result.Status is XamlThemeChangeStatus.Rejected or XamlThemeChangeStatus.Busy
                or XamlThemeChangeStatus.PreferenceSaved)
                this.ShowWarningToast(result.Message);
            else if (!result.Succeeded)
                this.ShowErrorToast(result.Message);
        }
        catch (Exception ex)
        {
            this.ShowErrorToast("无法更改主题启用状态", ex);
            var actual = ViewModel.XamlThemeService.EnabledThemes.Contains(kvp.Key);
            if ((switcher.IsChecked == true) != actual)
                switcher.IsChecked = actual;
        }
        finally
        {
            _isChangingThemeEnabled = false;
        }
    }

    private void ButtonOpenThemeLoadOrderDrawer_OnClick(object? sender, RoutedEventArgs e)
    {
        OpenDrawer("ThemeSortingDrawer");
    }
}
