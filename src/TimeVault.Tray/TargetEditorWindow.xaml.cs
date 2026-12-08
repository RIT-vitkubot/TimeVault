using System.Windows;
using TimeVault.Core.Config;

namespace TimeVault.Tray;

public partial class TargetEditorWindow : Window
{
    public BackupTarget Result { get; }

    public TargetEditorWindow(BackupTarget target)
    {
        InitializeComponent();
        Result = target;
        NameBox.Text = target.Name;
        PathBox.Text = target.Path;
        UserBox.Text = target.UserName ?? "";
        PasswordHint.Text = target.HasPassword
            ? "Heslo je uložené. Nech prázdné, pokud ho nechceš měnit."
            : "Heslo se uloží zašifrované jen pro tento počítač.";
    }

    private bool Apply()
    {
        var path = PathBox.Text.Trim();
        if (NameBox.Text.Trim().Length == 0 || path.Length == 0)
        {
            MessageBox.Show("Vyplň název a cestu.", "Cíl zálohy");
            return false;
        }
        Result.Name = NameBox.Text.Trim();
        Result.Path = path.TrimEnd('\\', '/') is { Length: > 2 } p ? p : path;
        Result.UserName = string.IsNullOrWhiteSpace(UserBox.Text) ? null : UserBox.Text.Trim();
        Result.NewPassword = PasswordBox.Password.Length > 0 ? PasswordBox.Password : (Result.UserName == null ? "" : null);
        return true;
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (!Apply()) return;
        IsEnabled = false;
        try { await MainWindow.TestTargetAsync(Result); }
        finally { IsEnabled = true; }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Apply()) DialogResult = true;
    }
}
