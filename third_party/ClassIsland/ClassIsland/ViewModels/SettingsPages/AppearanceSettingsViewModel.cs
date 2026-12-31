using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia.Media;
using ClassIsland.Core;
using ClassIsland.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.ViewModels.SettingsPages;

public partial class AppearanceSettingsViewModel(SettingsService settingsService) : ObservableRecipient
{
    [ObservableProperty] private string _fontSizeTestText = "风带来故事的种子，时间使之发芽。The quick brown fox jumps over a lazy dog.";
    
    public ObservableCollection<FontFamily> FontFamilies { get; } =
        new([..FontManager.Current.SystemFonts, MainWindow.DefaultFontFamily]);
    
    public SettingsService SettingsService { get; } = settingsService;

    /// <summary>嵌入 ExusiAI 时，明暗主题由宿主统一接管。</summary>
    public bool IsEmbedded => (Avalonia.Application.Current as ClassIsland.App)?.EmbeddedOptions is not null;
}
