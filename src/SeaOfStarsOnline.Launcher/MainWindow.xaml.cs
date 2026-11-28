using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaColor = System.Windows.Media.Color;
using MediaBrush = System.Windows.Media.SolidColorBrush;

namespace SeaOfStarsOnline.Launcher;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _lobbyPollTimer;
    private string _gameDir = "";
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();

        _lobbyPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _lobbyPollTimer.Tick += (_, _) => PollLobbyCode();

        var detected = ModInstaller.DetectSeaOfStarsDir();
        if (!string.IsNullOrWhiteSpace(detected))
        {
            _ = SetGameDirAsync(detected, autoInstall: false);
        }
        else
        {
            RefreshStatus();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    internal void SelectTab(bool host)
    {
        if (host) HostTab_Click(this, new RoutedEventArgs());
        else JoinTab_Click(this, new RoutedEventArgs());
    }

    private void HostTab_Click(object sender, RoutedEventArgs e)
    {
        HostPanel.Visibility = Visibility.Visible;
        JoinPanel.Visibility = Visibility.Collapsed;
        HostTabButton.BorderBrush = new MediaBrush(MediaColor.FromRgb(0xF5, 0xC5, 0x42));
        HostTabButton.BorderThickness = new Thickness(1.5);
        HostTabButton.Background = new MediaBrush(MediaColor.FromRgb(0x1B, 0x25, 0x4A));
        JoinTabButton.BorderBrush = new MediaBrush(MediaColor.FromRgb(0x24, 0x31, 0x5E));
        JoinTabButton.BorderThickness = new Thickness(1);
        JoinTabButton.Background = new MediaBrush(MediaColor.FromRgb(0x11, 0x18, 0x34));
    }

    private void JoinTab_Click(object sender, RoutedEventArgs e)
    {
        HostPanel.Visibility = Visibility.Collapsed;
        JoinPanel.Visibility = Visibility.Visible;
        JoinTabButton.BorderBrush = new MediaBrush(MediaColor.FromRgb(0x6C, 0xD4, 0xFF));
        JoinTabButton.BorderThickness = new Thickness(1.5);
        JoinTabButton.Background = new MediaBrush(MediaColor.FromRgb(0x1B, 0x25, 0x4A));
        HostTabButton.BorderBrush = new MediaBrush(MediaColor.FromRgb(0x24, 0x31, 0x5E));
        HostTabButton.BorderThickness = new Thickness(1);
        HostTabButton.Background = new MediaBrush(MediaColor.FromRgb(0x11, 0x18, 0x34));
    }

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select the Sea of Stars folder (containing SeaOfStars.exe)",
            UseDescriptionForTitle = true
        };
        if (Directory.Exists(_gameDir)) dlg.SelectedPath = _gameDir;

        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            await SetGameDirAsync(dlg.SelectedPath, autoInstall: true);
        }
    }

    private async Task SetGameDirAsync(string dir, bool autoInstall)
    {
        _gameDir = dir.Trim();
        GameDirBox.Text = _gameDir;
        TryLoadGameIcon(_gameDir);
        RefreshStatus();

        if (!autoInstall) return;

        var check = ModInstaller.Check(_gameDir);
        if (!check.IsValidGameDir)
        {
            FooterStatusText.Text = "SeaOfStars.exe not found in that folder.";
            return;
        }

        if (!check.IsUpToDate)
        {
            await EnsureInstalledAsync();
        }
    }

    private void TryLoadGameIcon(string dir)
    {
        try
        {
            var exe = Path.Combine(dir, "SeaOfStars.exe");
            if (!File.Exists(exe)) return;
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            if (icon is null) return;
            var src = Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(40, 40));
            src.Freeze();
            GameIconImage.Source = src;
            GameIconImage.Visibility = Visibility.Visible;
            EclipseEmblem.Visibility = Visibility.Collapsed;
            Icon = src;
        }
        catch { }
    }

    private void RefreshStatus()
    {
        var check = ModInstaller.Check(_gameDir);
        InstallStatusText.Text = check.Summary;

        if (!check.IsValidGameDir)
        {
            StatusDot.Fill = new MediaBrush(MediaColor.FromRgb(0x8A, 0x96, 0xB8));
        }
        else if (check.IsUpToDate)
        {
            StatusDot.Fill = new MediaBrush(MediaColor.FromRgb(0x5C, 0xE0, 0xA8));
        }
        else
        {
            StatusDot.Fill = new MediaBrush(MediaColor.FromRgb(0xF5, 0xA6, 0x42));
        }

        HostLaunchButton.IsEnabled = !_busy && check.IsValidGameDir;
        JoinLaunchButton.IsEnabled = !_busy && check.IsValidGameDir;
    }

    private async Task<bool> EnsureInstalledAsync()
    {
        var check = ModInstaller.Check(_gameDir);
        if (!check.IsValidGameDir)
        {
            FooterStatusText.Text = "Select your Sea of Stars folder first.";
            return false;
        }

        if (check.IsUpToDate) return true;

        _busy = true;
        RefreshStatus();
        try
        {
            await ModInstaller.InstallAsync(_gameDir, msg =>
                Dispatcher.Invoke(() => FooterStatusText.Text = msg));
            RefreshStatus();
            return true;
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = "Install failed: " + ex.Message;
            System.Windows.MessageBox.Show(ex.Message, "Sea of Stars Online", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private async void HostLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await EnsureInstalledAsync()) return;

        LaunchGame(isHost: true, joinCode: null);
        HostLobbyCodeBox.Text = "Waiting for lobby code...";
        CopyCodeButton.IsEnabled = false;
        _lobbyPollTimer.Start();
    }

    private async void JoinLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var code = JoinCodeBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            FooterStatusText.Text = "Paste the host's Lobby Code first.";
            return;
        }
        if (!await EnsureInstalledAsync()) return;

        LaunchGame(isHost: false, joinCode: code);
    }

    private void LaunchGame(bool isHost, string? joinCode)
    {
        var exe = Path.Combine(_gameDir, "SeaOfStars.exe");
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = _gameDir,
            UseShellExecute = false
        };
        psi.Environment["SOSO_TRANSPORT"] = "steam";
        if (isHost)
        {
            psi.Environment["SOSO_HOST"] = "1";
            psi.Environment.Remove("SOSO_JOIN");
        }
        else
        {
            psi.Environment["SOSO_JOIN"] = joinCode!;
            psi.Environment.Remove("SOSO_HOST");
        }

        Process.Start(psi);
        FooterStatusText.Text = isHost
            ? "Game launched as Host — waiting for Steam Lobby Code..."
            : $"Game launched — joining {joinCode}...";
    }

    private void PollLobbyCode()
    {
        try
        {
            var logPath = Path.Combine(_gameDir, "BepInEx", "config", "seaofstars-online", "plugin.log");
            if (!File.Exists(logPath)) return;

            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            var matches = Regex.Matches(text, @"lobby(?: created)?[=: ]+([0-9]{10,22}|MOCK[A-Z0-9]+)", RegexOptions.IgnoreCase);
            if (matches.Count > 0)
            {
                var code = matches[^1].Groups[1].Value;
                HostLobbyCodeBox.Text = code;
                CopyCodeButton.IsEnabled = true;
                FooterStatusText.Text = "Lobby ready — share this code with your friend!";
            }
        }
        catch { }
    }

    private void CopyCode_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(HostLobbyCodeBox.Text) && !HostLobbyCodeBox.Text.StartsWith("Waiting"))
        {
            System.Windows.Clipboard.SetText(HostLobbyCodeBox.Text);
            FooterStatusText.Text = "Lobby code copied to clipboard.";
        }
    }
}
