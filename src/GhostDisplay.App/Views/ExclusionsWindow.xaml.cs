using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using GhostDisplay.App.Helpers;

namespace GhostDisplay.App.Views;

public partial class ExclusionsWindow : Window
{
    public ObservableCollection<string> Items { get; }

    public ExclusionsWindow(IEnumerable<string> currentItems, string backdropStyle, double tintOpacity)
    {
        InitializeComponent();
        Items = new ObservableCollection<string>(currentItems.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        ProcessList.ItemsSource = Items;

        SourceInitialized += (_, _) =>
        {
            WindowBackdropHelper.ApplyBackdrop(this, backdropStyle, Math.Max(0.40, tintOpacity), RootSurface);
        };
    }

    private void AddFromInput()
    {
        string raw = ProcessInput.Text.Trim();
        if (raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            raw = raw[..^4];

        if (string.IsNullOrWhiteSpace(raw)) return;

        if (!Items.Any(x => string.Equals(x, raw, StringComparison.OrdinalIgnoreCase)))
            Items.Add(raw);

        ProcessInput.Clear();
        ProcessInput.Focus();
    }

    private void OnAddClick(object sender, RoutedEventArgs e) => AddFromInput();

    private void OnInputKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddFromInput();
            e.Handled = true;
        }
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string name })
            Items.Remove(name);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }
}
