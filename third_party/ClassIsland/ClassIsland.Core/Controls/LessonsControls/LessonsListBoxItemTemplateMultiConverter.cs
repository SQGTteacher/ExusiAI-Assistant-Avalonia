using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml.Templates;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using ClassIsland.Shared.Models.Profile;

namespace ClassIsland.Core.Controls.LessonsControls;

internal class LessonsListBoxItemTemplateMultiConverter : AvaloniaObject, IMultiValueConverter
{
    public static readonly StyledProperty<DataTemplate> MinimizedDataTemplateProperty = AvaloniaProperty.Register<LessonsListBoxItemTemplateMultiConverter, DataTemplate>(
        nameof(MinimizedDataTemplate));
    public DataTemplate MinimizedDataTemplate
    {
        get => GetValue(MinimizedDataTemplateProperty);
        set => SetValue(MinimizedDataTemplateProperty, value);
    
    }

    public static readonly StyledProperty<DataTemplate> ExpandedDataTemplateProperty = AvaloniaProperty.Register<LessonsListBoxItemTemplateMultiConverter, DataTemplate>(
        nameof(ExpandedDataTemplate));
    public DataTemplate ExpandedDataTemplate
    {
        get => GetValue(ExpandedDataTemplateProperty);
        set => SetValue(ExpandedDataTemplateProperty, value);
    
    }

    public static readonly StyledProperty<DataTemplate> SeparatorDataTemplateProperty = AvaloniaProperty.Register<LessonsListBoxItemTemplateMultiConverter, DataTemplate>(
        nameof(SeparatorDataTemplate));
    public DataTemplate SeparatorDataTemplate
    {
        get => GetValue(SeparatorDataTemplateProperty);
        set => SetValue(SeparatorDataTemplateProperty, value);
    
    }

    public DataTemplate BlankDataTemplate { get; } = new();


    public object? Convert(IList<object?> values, Type targetType, object parameter, CultureInfo culture)
    {
        // 传入参数：
        // [0]: int              TimeType
        // [1]: bool             IsHideDefault
        // [2]: TimeLayoutItem   SelectedItem
        // [3]: TimeLayoutItem   CurrentItem
        // [4]: bool             DiscardHidingDefault (reserved)
        // [5]: bool             ShowCurrentTimeLayoutItemOnlyOnClass
        // [6]: bool             HideFinishedClass
        // [7]: ICollection<...> ValidTimePoints
        // [8]: bool             IsLiveUpdatingEnabled
        if (values.Count < 8)
            return BlankDataTemplate;
        if (values[0] is not int timeType ||
            values[1] is not bool isHideDefault ||
            values[4] is not bool discardHidingDefault ||
            values[5] is not bool showCurrentTimeLayoutItemOnlyOnClass ||
            values[6] is not bool hideFinishedClass)
        {
            return BlankDataTemplate;
        }

        if (timeType == 3)
        {
            return BlankDataTemplate;
        }

        var selectedItem = values[2] as TimeLayoutItem;
        var currentItem = values[3] as TimeLayoutItem;
        if (currentItem != selectedItem && selectedItem?.TimeType == 0 && showCurrentTimeLayoutItemOnlyOnClass)
            return BlankDataTemplate;

        if (values[7] is ICollection<TimeLayoutItem> validTimePoints &&
            (currentItem == null || !validTimePoints.Contains(currentItem)))
        {
            return BlankDataTemplate;
        }

        var itemDateTime = (currentItem?.TimeType == 2) ? currentItem?.StartTime : currentItem?.EndTime;

        // 这里原来直接 IAppHost.GetService<IExactTimeService>()。IAppHost.Host 是静态字段，
        // 停机时会被置空、服务作用域也会被释放，于是 Convert 抛 ArgumentException；
        // 而 Convert 会在控件解绑（窗口关闭、页面切走）时被重新求值，
        // 异常会沿着 OnDetachedFromLogicalTree → HandleClosed 一路冒到消息循环把进程终结。
        // 取不到时钟时无法判断"课程是否已结束"，此时应保持原有模板（显示课程），
        // 而不是返回 BlankDataTemplate 把界面清空——这是符合控件语义的降级，不是吞异常。
        if (hideFinishedClass)
        {
            var finishedBySelection = selectedItem?.StartTime is { } start && itemDateTime < start;
            var finishedByClock = itemDateTime.HasValue
                                  && IAppHost.TryGetService<IExactTimeService>() is { } clock
                                  && itemDateTime.Value < clock.GetCurrentLocalDateTime().TimeOfDay;
            if (finishedBySelection || finishedByClock)
            {
                return BlankDataTemplate;
            }
        }

        if (timeType == 2)
        {
            return SeparatorDataTemplate;
        }

        var hide = (timeType == 1 || (isHideDefault && !discardHidingDefault)) && selectedItem != currentItem;
        if (hide)
        {
            return BlankDataTemplate;
        }

        return selectedItem == currentItem ? ExpandedDataTemplate : MinimizedDataTemplate;
    }
}