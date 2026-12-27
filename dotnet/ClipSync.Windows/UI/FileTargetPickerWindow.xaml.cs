using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipSync.Windows.Network;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;

namespace ClipSync.Windows.UI;

/// <summary>
/// 多设备在线时拖拽文件弹出的轻量目标设备选择窗口。
/// </summary>
public partial class FileTargetPickerWindow : Window
{
    private readonly FileTargetDevice _defaultTarget;

    public FileTargetDevice? SelectedDevice { get; private set; }

    public FileTargetPickerWindow(
        IReadOnlyList<FileTargetDevice> targets,
        string? preferredDeviceId,
        string fileSummary)
    {
        InitializeComponent();
        FileSummaryText.Text = fileSummary;

        _defaultTarget = targets.FirstOrDefault(t => string.Equals(t.DeviceId, preferredDeviceId, StringComparison.Ordinal))
                         ?? targets[0];

        foreach (var device in targets)
        {
            var isPreferred = string.Equals(device.DeviceId, _defaultTarget.DeviceId, StringComparison.Ordinal);
            DeviceOptionsPanel.Children.Add(BuildDeviceButton(device, isPreferred));
        }
    }

    private System.Windows.Controls.Button BuildDeviceButton(FileTargetDevice device, bool isDefault)
    {
        var borderBrush = new SolidColorBrush(isDefault
            ? MediaColor.FromRgb(0, 179, 134)
            : MediaColor.FromRgb(229, 234, 242));
        var bgBrush = new SolidColorBrush(isDefault
            ? MediaColor.FromRgb(236, 250, 245)
            : MediaColor.FromRgb(248, 250, 252));
        var hoverBg = new SolidColorBrush(MediaColor.FromRgb(230, 248, 243));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconTile = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(device.HasLan
                ? MediaColor.FromRgb(230, 248, 243)
                : MediaColor.FromRgb(235, 245, 255)),
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = device.PlatformGlyph,
                FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 15,
                Foreground = new SolidColorBrush(device.HasLan
                    ? MediaColor.FromRgb(4, 120, 87)
                    : MediaColor.FromRgb(29, 78, 216)),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(iconTile, 0);
        grid.Children.Add(iconTile);

        var textCol = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = device.DeviceName,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(MediaColor.FromRgb(15, 23, 42)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 175
        });
        if (isDefault)
        {
            titleRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(MediaColor.FromRgb(209, 250, 229)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "默认",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(MediaColor.FromRgb(4, 120, 87))
                }
            });
        }
        textCol.Children.Add(titleRow);
        textCol.Children.Add(new TextBlock
        {
            Text = device.SubtitleText,
            FontSize = 11.5,
            Foreground = new SolidColorBrush(MediaColor.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 2, 0, 0)
        });
        Grid.SetColumn(textCol, 1);
        grid.Children.Add(textCol);

        var channelPill = new Border
        {
            Background = new SolidColorBrush(device.HasLan
                ? MediaColor.FromRgb(230, 248, 243)
                : MediaColor.FromRgb(235, 245, 255)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = device.ChannelBadgeText,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(device.HasLan
                    ? MediaColor.FromRgb(4, 120, 87)
                    : MediaColor.FromRgb(29, 78, 216))
            }
        };
        Grid.SetColumn(channelPill, 2);
        grid.Children.Add(channelPill);

        var card = new Border
        {
            Background = bgBrush,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(isDefault ? 1.4 : 1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(12, 10, 12, 10),
            Child = grid
        };

        var btn = new System.Windows.Controls.Button
        {
            Content = card,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
            Cursor = System.Windows.Input.Cursors.Hand,
            FocusVisualStyle = null
        };

        var template = new ControlTemplate(typeof(System.Windows.Controls.Button));
        template.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
        btn.Template = template;

        MediaBrush originalBg = bgBrush;
        btn.MouseEnter += (_, _) => card.Background = hoverBg;
        btn.MouseLeave += (_, _) => card.Background = originalBg;
        btn.Click += (_, _) =>
        {
            SelectedDevice = device;
            DialogResult = true;
            Close();
        };

        return btn;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        SelectedDevice = null;
        DialogResult = false;
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SelectedDevice = null;
            DialogResult = false;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            SelectedDevice = _defaultTarget;
            DialogResult = true;
            Close();
            e.Handled = true;
        }
    }
}
