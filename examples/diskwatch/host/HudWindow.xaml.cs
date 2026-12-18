using System.Windows;

namespace DiskwatchWindows;

public partial class HudWindow : Window
{
    public HudWindow()
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Left = work.Right - Width - 20;
        Top = work.Bottom - Height - 20;
    }

    public void UpdateView(string summary, double usedPct, bool alertActive, IEnumerable<string> topDirs)
    {
        SummaryText.Text = summary;
        UsageBar.Value = Math.Clamp(usedPct, 0, 100);
        UsageBar.Foreground = alertActive
            ? System.Windows.Media.Brushes.OrangeRed
            : System.Windows.Media.Brushes.DeepSkyBlue;
        TopDirsList.Items.Clear();
        foreach (var row in topDirs)
        {
            TopDirsList.Items.Add(row);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Hide();
}
