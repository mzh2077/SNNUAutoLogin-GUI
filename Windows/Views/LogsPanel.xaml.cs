using Microsoft.UI.Xaml.Controls;

namespace SNNUAutoLogin.Views;

/// <summary>主页「最近事件」卡片独立 UserControl，向主窗口暴露受控子控件引用。</summary>
public sealed partial class LogsPanel : UserControl
{
    public LogsPanel()
    {
        InitializeComponent();
    }

    public Expander LogCard => LogCardControl;
    public TextBlock LogBadge => LogBadgeControl;
    public HyperlinkButton LogCopyBtn => LogCopyBtnControl;
    public HyperlinkButton LogClearBtn => LogClearBtnControl;
    public ScrollViewer LogScroll => LogScrollControl;
    public ItemsControl LogEvents => LogEventsControl;
    public TextBlock LogEmptyText => LogEmptyTextControl;
}
