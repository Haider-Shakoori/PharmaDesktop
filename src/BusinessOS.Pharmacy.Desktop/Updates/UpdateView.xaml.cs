using System.Windows.Controls;
using System.Windows.Threading;

namespace BusinessOS.Pharmacy.Desktop.Updates;

public partial class UpdateView : UserControl
{
    private readonly DispatcherTimer _historyRefresh = new() { Interval = TimeSpan.FromSeconds(2) };

    public UpdateView()
    {
        InitializeComponent();
        _historyRefresh.Tick += (_, _) => (DataContext as UpdateViewModel)?.RefreshSyncHistory();
        Loaded += (_, _) =>
        {
            (DataContext as UpdateViewModel)?.RefreshSyncHistory();
            _historyRefresh.Start();
        };
        Unloaded += (_, _) =>
        {
            _historyRefresh.Stop();
            (DataContext as UpdateViewModel)?.SyncHistory.Clear();
        };
    }
}
