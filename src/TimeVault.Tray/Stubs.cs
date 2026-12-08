using System.Windows.Controls;
using TimeVault.Core.Config;
namespace TimeVault.Tray.Pages {
public class JobsPage : UserControl {}
public class TimelinePage : UserControl { public void OpenPath(string p) {} public void SelectTab(int i) {} }
public class TargetsPage : UserControl {}
public class HistoryPage : UserControl {}
public class SettingsPage : UserControl {}
public class JobEditorPage : UserControl { public JobEditorPage(BackupJob j, bool n) {} }
public class TargetEditorPage : UserControl { public TargetEditorPage(BackupTarget j, bool n) {} }
}
