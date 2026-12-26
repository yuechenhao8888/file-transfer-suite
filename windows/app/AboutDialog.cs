using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows;
using FT.Windows.Localization;

namespace FT.Windows;

// 通用「关于本软件」WPF 模态弹窗，遵循 TTT Lab 统一界面范式
public sealed class AboutDialog : Window
{
    public const string DefaultAppsUrl = "https://apps.tttlab.com";
    public const string DefaultWebUrl = "https://www.tttlab.com";
    public const string DefaultEmail = "contact@tttlab.com";
    public const string DefaultCopyright = "© 2026 TTT Lab";
    public const string DefaultAccentHex = "#1D63ED";

    private readonly string email;
    private readonly Action<Window>? onLicenses;
    private readonly Button copyButton;
    private readonly DispatcherTimer copyTimer;
    private readonly SolidColorBrush accentBrush;
    private readonly SolidColorBrush accentSoftBrush;
    private readonly SolidColorBrush accentBorderBrush;

    public AboutDialog(
        string appName,
        string version,
        string summary,
        Action<Window>? onLicenses = null,
        string appsUrl = DefaultAppsUrl,
        string webUrl = DefaultWebUrl,
        string email = DefaultEmail,
        string copyrightText = DefaultCopyright,
        string accentHex = DefaultAccentHex)
    {
        this.email = (email ?? "").Trim();
        this.onLicenses = onLicenses;

        var accentColor = ParseColor(accentHex, DefaultAccentHex);
        accentBrush = FreezeBrush(accentColor);
        accentSoftBrush = FreezeBrush(BlendWithWhite(accentColor, 0.90));
        accentBorderBrush = FreezeBrush(BlendWithWhite(accentColor, 0.68));
        var accentPressedBrush = FreezeBrush(BlendWithWhite(accentColor, 0.82));
        var inkBrush = FreezeBrush(Color.FromRgb(0x18, 0x28, 0x42));
        var mutedBrush = FreezeBrush(Color.FromRgb(0x60, 0x71, 0x8A));
        var labelBrush = FreezeBrush(Color.FromRgb(0x76, 0x87, 0x9E));
        var footerBrush = FreezeBrush(Color.FromRgb(0x88, 0x96, 0x9F));
        var dividerBrush = FreezeBrush(Color.FromRgb(0xE6, 0xEC, 0xF5));

        Title = Loc.Current.AboutTitle;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        FontSize = 13;
        Foreground = inkBrush;
        Background = Brushes.White;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        var rootStack = new StackPanel();

        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(new TextBlock
        {
            Text = (appName ?? "").Trim(),
            FontSize = 19,
            FontWeight = FontWeights.Bold,
            Foreground = inkBrush,
            VerticalAlignment = VerticalAlignment.Center
        });

        string versionText = FormatVersion(version);
        if (versionText.Length > 0)
        {
            header.Children.Add(new Border
            {
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = accentSoftBrush,
                BorderBrush = accentBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 2, 9, 2),
                Child = new TextBlock
                {
                    Text = versionText,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = accentBrush
                }
            });
        }
        rootStack.Children.Add(header);

        rootStack.Children.Add(new TextBlock
        {
            Text = (summary ?? "").Trim(),
            Margin = new Thickness(0, 8, 0, 0),
            FontSize = 13,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 38,
            LineHeight = 19
        });

        rootStack.Children.Add(MakeDivider(dividerBrush, 16, 12));

        var infoGrid = new Grid();
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        string cleanAppsUrl = (appsUrl ?? "").Trim();
        string cleanWebUrl = (webUrl ?? "").Trim();

        AddGridItem(infoGrid, MakeInfoLabel(Loc.Current.Releases, labelBrush, 0), 0, 0);
        var appsBtn = MakeLinkButton($"{DisplayUrl(cleanAppsUrl)} ↗", cleanAppsUrl, accentSoftBrush, accentPressedBrush, 0);
        Grid.SetColumnSpan(appsBtn, 2);
        AddGridItem(infoGrid, appsBtn, 0, 1);

        AddGridItem(infoGrid, MakeInfoLabel(Loc.Current.Website, labelBrush, 8), 1, 0);
        var webBtn = MakeLinkButton($"{DisplayUrl(cleanWebUrl)} ↗", cleanWebUrl, accentSoftBrush, accentPressedBrush, 8);
        Grid.SetColumnSpan(webBtn, 2);
        AddGridItem(infoGrid, webBtn, 1, 1);

        AddGridItem(infoGrid, MakeInfoLabel(Loc.Current.Email, labelBrush, 8), 2, 0);
        var emailBox = new TextBox
        {
            Text = this.email,
            IsReadOnly = true,
            IsTabStop = false,
            FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"),
            FontSize = 13,
            Foreground = inkBrush,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(-2, 8, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.IBeam,
            CaretBrush = inkBrush,
            SelectionBrush = accentBorderBrush,
            Template = BuildSelectableTextTemplate()
        };
        AddGridItem(infoGrid, emailBox, 2, 1);

        copyButton = MakeCopyButton();
        copyButton.Margin = new Thickness(0, 8, 0, 0);
        copyButton.Click += CopyEmail;
        AddGridItem(infoGrid, copyButton, 2, 2);

        rootStack.Children.Add(infoGrid);
        rootStack.Children.Add(MakeDivider(dividerBrush, 14, 12));

        var footer = new DockPanel();
        if (onLicenses != null)
        {
            var licBtn = MakeFooterLinkButton(Loc.Current.Licenses, mutedBrush, accentSoftBrush);
            DockPanel.SetDock(licBtn, Dock.Right);
            licBtn.Click += (_, _) => this.onLicenses?.Invoke(this);
            footer.Children.Add(licBtn);
        }
        footer.Children.Add(new TextBlock
        {
            Text = (copyrightText ?? "").Trim(),
            FontSize = 12,
            Foreground = footerBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        rootStack.Children.Add(footer);

        Content = new Border
        {
            Width = 428,
            Background = Brushes.White,
            Padding = new Thickness(24, 22, 24, 18),
            Child = rootStack
        };

        copyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        copyTimer.Tick += ResetCopyState;
        Closed += (_, _) => copyTimer.Stop();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                Close();
            }
        };
    }

    public static void Show(
        Window? owner,
        string appName,
        Version? version,
        string summary,
        string? licensesText = null,
        string accentHex = DefaultAccentHex)
    {
        Action<Window>? licensesAction = string.IsNullOrWhiteSpace(licensesText)
            ? null
            : dialog => ShowLicenses(dialog, licensesText, accentHex);
        var dialog = new AboutDialog(appName, FormatVersion(version), summary, licensesAction, accentHex: accentHex)
        {
            Owner = owner,
            Icon = owner?.Icon
        };
        if (owner == null)
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        dialog.ShowDialog();
    }

    public static void ShowLicenses(Window owner, string licensesText, string accentHex = DefaultAccentHex)
    {
        var accentBrush = FreezeBrush(ParseColor(accentHex, DefaultAccentHex));
        var box = new TextBox
        {
            Text = licensesText,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(8),
            BorderThickness = new Thickness(1),
            BorderBrush = accentBrush,
            Background = Brushes.White,
            Foreground = FreezeBrush(Color.FromRgb(0x18, 0x28, 0x42)),
            Template = BuildLicenseBoxTemplate()
        };
        var window = new Window
        {
            Title = Loc.Current.Licenses,
            Icon = owner.Icon,
            Owner = owner,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            FontSize = 13,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Width = Math.Min(620, SystemParameters.WorkArea.Width - 40),
            Height = Math.Min(520, SystemParameters.WorkArea.Height - 40),
            Background = Brushes.White,
            UseLayoutRounding = true,
            Content = box
        };
        TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        window.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                window.Close();
            }
        };
        window.ShowDialog();
    }

    public static string FormatVersion(Version? version) =>
        version == null ? "" : $"v{version.ToString(2)}";

    public static string FormatVersion(string? version)
    {
        string text = (version ?? "").Trim();
        if (text.Length == 0)
            return "";
        return text.StartsWith('v') || text.StartsWith('V') ? text : $"v{text}";
    }

    public static string DisplayUrl(string? url)
    {
        string text = (url ?? "").Trim();
        if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            text = text["https://".Length..];
        else if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            text = text["http://".Length..];
        return text.TrimEnd('/');
    }

    private static void AddGridItem(Grid grid, UIElement element, int row, int col)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, col);
        grid.Children.Add(element);
    }

    private static Border MakeDivider(Brush brush, double top, double bottom) => new()
    {
        Height = 1,
        Background = brush,
        Margin = new Thickness(0, top, 0, bottom)
    };

    private static TextBlock MakeInfoLabel(string text, Brush brush, double topMargin) => new()
    {
        Text = text,
        FontSize = 12.5,
        Foreground = brush,
        FontWeight = FontWeights.Medium,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, topMargin, 0, 0)
    };

    private Button MakeLinkButton(string text, string url, Brush hoverBrush, Brush pressedBrush, double topMargin)
    {
        var btn = new Button
        {
            Content = text,
            ToolTip = url,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = accentBrush,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            MinHeight = 26,
            Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(-6, topMargin, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null,
            Template = BuildFlatButtonTemplate(HorizontalAlignment.Left, hoverBrush, pressedBrush, null)
        };
        btn.Click += (_, _) => OpenHttpUrl(url);
        return btn;
    }

    private Button MakeCopyButton()
    {
        var normalBg = FreezeBrush(Color.FromRgb(0xF7, 0xF9, 0xFC));
        var normalFg = FreezeBrush(Color.FromRgb(0x4A, 0x5D, 0x78));
        var normalBorder = FreezeBrush(Color.FromRgb(0xD3, 0xDC, 0xE8));

        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Surface";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, accentSoftBrush, "Surface"));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, accentBorderBrush, "Surface"));
        hover.Setters.Add(new Setter(ForegroundProperty, accentBrush));
        template.Triggers.Add(hover);

        var copied = new Trigger { Property = TagProperty, Value = "Copied" };
        copied.Setters.Add(new Setter(Border.BackgroundProperty, accentSoftBrush, "Surface"));
        copied.Setters.Add(new Setter(Border.BorderBrushProperty, accentBorderBrush, "Surface"));
        copied.Setters.Add(new Setter(ForegroundProperty, accentBrush));
        copied.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        template.Triggers.Add(copied);

        return new Button
        {
            Content = Loc.Current.Copy,
            Background = normalBg,
            Foreground = normalFg,
            BorderBrush = normalBorder,
            BorderThickness = new Thickness(1),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Width = 72,
            Height = 26,
            MinHeight = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Template = template
        };
    }

    private Button MakeFooterLinkButton(string text, Brush normalFg, Brush hoverBg) => new()
    {
        Content = text,
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        Foreground = normalFg,
        FontSize = 12,
        FontWeight = FontWeights.Medium,
        Cursor = Cursors.Hand,
        MinHeight = 24,
        Padding = new Thickness(6, 0, 6, 0),
        FocusVisualStyle = null,
        Template = BuildFlatButtonTemplate(HorizontalAlignment.Center, hoverBg, hoverBg, accentBrush)
    };

    private static ControlTemplate BuildFlatButtonTemplate(
        HorizontalAlignment alignment,
        Brush hoverBg,
        Brush pressedBg,
        Brush? hoverFg)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "Surface";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, alignment);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "Surface"));
        if (hoverFg != null)
            hover.Setters.Add(new Setter(ForegroundProperty, hoverFg));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, pressedBg, "Surface"));
        template.Triggers.Add(pressed);

        return template;
    }

    private static ControlTemplate BuildSelectableTextTemplate()
    {
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.Name = "PART_ContentHost";
        scroll.SetValue(MarginProperty, new Thickness(0));
        scroll.SetValue(PaddingProperty, new Thickness(0));
        scroll.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        return new ControlTemplate(typeof(TextBox)) { VisualTree = scroll };
    }

    private static ControlTemplate BuildLicenseBoxTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));

        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.Name = "PART_ContentHost";
        border.AppendChild(scroll);

        return new ControlTemplate(typeof(TextBox)) { VisualTree = border };
    }

    private static void OpenHttpUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private void CopyEmail(object sender, RoutedEventArgs e)
    {
        if (!TryCopyText(email))
            return;
        copyButton.Content = Loc.Current.Copied;
        copyButton.Tag = "Copied";
        copyTimer.Stop();
        copyTimer.Start();
    }

    private static bool TryCopyText(string text)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (ExternalException)
            {
                Thread.Sleep(20);
            }
        }
        try
        {
            Clipboard.SetDataObject(text, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ResetCopyState(object? sender, EventArgs e)
    {
        copyTimer.Stop();
        copyButton.Content = Loc.Current.Copy;
        copyButton.Tag = null;
    }

    private static Color ParseColor(string? hex, string fallbackHex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && ColorConverter.ConvertFromString(hex.Trim()) is Color parsed)
                return parsed;
        }
        catch { }
        return (Color)ColorConverter.ConvertFromString(fallbackHex)!;
    }

    private static Color BlendWithWhite(Color color, double whiteRatio) => Color.FromRgb(
        (byte)Math.Round(color.R + (255 - color.R) * whiteRatio),
        (byte)Math.Round(color.G + (255 - color.G) * whiteRatio),
        (byte)Math.Round(color.B + (255 - color.B) * whiteRatio));

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
