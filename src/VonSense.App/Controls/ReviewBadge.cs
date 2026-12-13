using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using VonSense.Core.Helpers;
using VonSense.Core.Models;

namespace VonSense.App.Controls;

public sealed class ReviewBadge : Border
{
    public static readonly StyledProperty<ReviewSeverity> SeverityProperty =
        AvaloniaProperty.Register<ReviewBadge, ReviewSeverity>(nameof(Severity));
    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<ReviewBadge, string>(nameof(Label), string.Empty);

    private readonly TextBlock _text = new() { FontSize = 11, FontWeight = FontWeight.SemiBold };

    protected override Type StyleKeyOverride => typeof(Border);

    public ReviewBadge()
    {
        Child = _text;
        CornerRadius = new CornerRadius(4);
        Padding = new Thickness(6, 2);
        ActualThemeVariantChanged += (_, _) => UpdateColors();
        UpdateColors();
    }

    public ReviewSeverity Severity
    {
        get => GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SeverityProperty) UpdateColors();
        if (change.Property == LabelProperty) _text.Text = Label;
    }

    private void UpdateColors()
    {
        var colors = ColorContrastHelper.ReviewBadge(Severity, ActualThemeVariant == ThemeVariant.Dark);
        Background = Brush.Parse(colors.Background);
        _text.Foreground = Brush.Parse(colors.Foreground);
    }
}
