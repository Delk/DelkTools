using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DelkTools.Modules.Network;

public partial class GroupView : UserControl
{
    public static readonly DependencyProperty HeaderProperty = DependencyProperty.Register(nameof(Header), typeof(string), typeof(GroupView), new PropertyMetadata(""));
    public string Header { get => (string)GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public event RoutedEventHandler? ToggleFavorite;
    private GroupRow[] _items = [];
    private bool _favoritesOnly;
    private bool _ascending;

    public GroupView() => InitializeComponent();

    internal void SetRows(GroupRow[] items, string label, string status)
    {
        QuantityLabel.Text = label;
        Summary.Text = status;
        if (_items.SequenceEqual(items)) return;
        _items = items;
        Apply();
    }

    private void Apply()
    {
        var offset = FindScroll(Rows)?.VerticalOffset ?? 0;
        var visible = _items.Where(row => !_favoritesOnly || row.Favorite)
            .OrderByDescending(row => row.Favorite)
            .ThenBy(row => _ascending ? row.Total : -row.Total)
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        Rows.ItemsSource = visible;
        if (offset > 0) FindScroll(Rows)?.ScrollToVerticalOffset(offset);
        Empty.Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static ScrollViewer? FindScroll(DependencyObject obj)
    {
        if (obj is ScrollViewer viewer) return viewer;
        for (var child = 0; child < VisualTreeHelper.GetChildrenCount(obj); child++)
            if (FindScroll(VisualTreeHelper.GetChild(obj, child)) is { } found) return found;
        return null;
    }

    private void FavoritesOnlyClicked(object sender, RoutedEventArgs e)
    {
        _favoritesOnly = !_favoritesOnly;
        FavoriteFilter.Content = _favoritesOnly ? "★" : "☆";
        Apply();
    }

    private void SortClicked(object sender, RoutedEventArgs e) { _ascending = !_ascending; Apply(); }
    private void RowFavoriteClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GroupRow row }) ToggleFavorite?.Invoke(row, e);
    }
}

internal sealed record GroupRow(string Key, string Name, string Value, string Hint, long Total, double ReceivedFraction,
    double SentFraction, bool Measured, bool Favorite, Brush FavoriteColor, ImageSource? Icon)
{
    public string Symbol => Favorite ? "★" : "☆";
    public Visibility IconVisibility => Icon == null ? Visibility.Collapsed : Visibility.Visible;
}

public sealed class TrafficBar : FrameworkElement
{
    public TrafficBar() => DataContextChanged += (_, _) => InvalidateVisual();
    protected override void OnRender(DrawingContext dc)
    {
        if (DataContext is not GroupRow row || ActualWidth <= 0 || ActualHeight <= 0) return;
        var received = ActualWidth * row.ReceivedFraction;
        var sent = ActualWidth * row.SentFraction;
        dc.DrawRoundedRectangle((Brush)FindResource("GridBrush"), null, new Rect(0, 0, ActualWidth, ActualHeight), 2, 2);
        if (received > 0)
            dc.DrawRoundedRectangle((Brush)FindResource(row.Measured ? "AccentBrush" : "MutedBrush"), null, new Rect(0, 0, received, ActualHeight), 2, 2);
        if (sent > 0)
            dc.DrawRoundedRectangle((Brush)FindResource("CyanBrush"), null, new Rect(received, 0, sent, ActualHeight), 2, 2);
    }
}
