using System.Windows.Controls;
using TimeVault.Core.Config;
namespace TimeVault.Tray.Pages {
public class TimelinePage : UserControl { public void OpenPath(string p) {} public void SelectTab(int i) {} }
public class TargetsPage : UserControl {}
public class HistoryPage : UserControl {}
public class SettingsPage : UserControl {}
public class TargetEditorPage : UserControl { public TargetEditorPage(BackupTarget j, bool n) {} }
}
