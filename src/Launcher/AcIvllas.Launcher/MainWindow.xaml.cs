using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.IO;
using System.Net.Http;
using Microsoft.Win32;
using System.Windows;
using AcIvllas.Bootstrapper;
using AcIvllas.Launcher.Core;
using AcIvllas.Security.Processes;

namespace AcIvllas.Launcher;

public partial class MainWindow : Window
{
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly LauncherApiClient _apiClient;
    private readonly ManagedModsSynchronizer _modsSynchronizer;
    private readonly ObservableCollection<ManagedOptionalMod> _optionalMods = [];
    private readonly ForgeInstaller _forgeInstaller = new();
    private readonly ForgeProfileLauncher _gameLauncher = new();
    private string? _accessToken;
    private CancellationTokenSource? _monitorCancellation;

    public MainWindow()
    {
        InitializeComponent();
        _apiClient = new LauncherApiClient(_httpClient);
        _modsSynchronizer = new ManagedModsSynchronizer(_apiClient);
        OptionalModsList.ItemsSource = _optionalMods;

        GameDirectoryTextBox.Text = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        JavaPathTextBox.Text = FindJavaExecutable();
        LoadSettings();
        Loaded += (_, _) => (string.IsNullOrWhiteSpace(UsernameTextBox.Text) ? UsernameTextBox : (FrameworkElement)PasswordInput).Focus();
    }

    private sealed record LauncherSettings(string? ApiAddress, string? Username, bool FingerprintConsent);

    private static string GetSettingsPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AcIvllasLauncher", "settings.json");

    private void LoadSettings()
    {
        try
        {
            var path = GetSettingsPath();
            if (!File.Exists(path)) return;
            var settings = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(path));
            if (settings is null) return;
            if (!string.IsNullOrWhiteSpace(settings.ApiAddress)) ApiAddressTextBox.Text = settings.ApiAddress;
            if (!string.IsNullOrWhiteSpace(settings.Username)) UsernameTextBox.Text = settings.Username;
            DeviceFingerprintConsentCheckBox.IsChecked = settings.FingerprintConsent;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private void SaveSettings(string apiAddress, string username)
    {
        try
        {
            var path = GetSettingsPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // The password is never stored.
            File.WriteAllText(path, JsonSerializer.Serialize(new LauncherSettings(
                apiAddress, username, DeviceFingerprintConsentCheckBox.IsChecked == true)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private string GetPassword() =>
        ShowPasswordCheckBox.IsChecked == true ? PasswordPlainTextBox.Text : PasswordInput.Password;

    private void ClearPassword()
    {
        PasswordInput.Clear();
        PasswordPlainTextBox.Clear();
    }

    private void ShowPasswordCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (PasswordInput is null || PasswordPlainTextBox is null) return; // fires during InitializeComponent
        var show = ShowPasswordCheckBox.IsChecked == true;
        if (show) PasswordPlainTextBox.Text = PasswordInput.Password;
        else PasswordInput.Password = PasswordPlainTextBox.Text;
        PasswordPlainTextBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PasswordInput.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        (show ? (FrameworkElement)PasswordPlainTextBox : PasswordInput).Focus();
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var username = UsernameTextBox.Text.Trim();
        var password = GetPassword();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            SetStatus("Укажите логин и пароль.", true);
            return;
        }
        if (DeviceFingerprintConsentCheckBox.IsChecked != true)
        {
            SetStatus("Для защиты от обхода банов подтвердите согласие на создание аппаратного отпечатка.", true);
            return;
        }

        Uri apiAddress;
        try
        {
            apiAddress = LauncherApiClient.NormalizeBaseAddress(ApiAddressTextBox.Text);
        }
        catch (ArgumentException ex)
        {
            SetStatus(ex.Message, true);
            return;
        }

        SetLoginBusy(true);
        _accessToken = null;
        try
        {
            SetStatus("Проверка логина и пароля...", false);
            var login = await _apiClient.LoginAsync(apiAddress, username, password);

            SetStatus("Регистрация устройства...", false);
            DeviceFingerprint fingerprint;
            try
            {
                fingerprint = DeviceFingerprintProvider.Create();
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException
                                           or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new InvalidOperationException("Не удалось создать отпечаток устройства: " + ex.Message, ex);
            }
            await _apiClient.RegisterDeviceAsync(login.AccessToken, fingerprint.Hash, fingerprint.MachineGuidHash,
                fingerprint.VolumeSerialHash, fingerprint.SmbiosUuidHash, fingerprint.SignalCount);

            SetStatus("Загрузка списка модов...", false);
            var noBuild = false;
            try
            {
                var contentManifest = await _apiClient.GetContentManifestAsync(login.AccessToken);
                LoadOptionalMods(contentManifest.Mods);
            }
            catch (LauncherApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Login itself worked; the admin just has not published a build yet.
                noBuild = true;
                _optionalMods.Clear();
            }

            _accessToken = login.AccessToken;
            SaveSettings(apiAddress.ToString(), username);
            if (string.IsNullOrWhiteSpace(PlayerNameTextBox.Text)) PlayerNameTextBox.Text = username;
            ShowLoggedIn(username);
            SetStatus(noBuild
                ? "Вход выполнен, но администратор ещё не опубликовал сборку. Запуск будет доступен позже."
                : $"Вход выполнен. Сессия действует до {login.ExpiresAt.LocalDateTime:g}.", false, success: !noBuild, warning: noBuild);
        }
        catch (OperationCanceledException)
        {
            _accessToken = null;
            SetStatus("Операция отменена.", true);
        }
        catch (Exception ex)
        {
            _accessToken = null;
            // LauncherApiException messages are already user-friendly.
            SetStatus(ex is HttpRequestException or InvalidOperationException ? ex.Message : "Ошибка входа: " + ex.Message, true);
        }
        finally
        {
            ClearPassword();
            SetLoginBusy(false);
        }
    }

    private void LogoutButton_Click(object sender, RoutedEventArgs e) => Logout("Вы вышли из аккаунта.");

    private void Logout(string message, bool isError = false)
    {
        _accessToken = null;
        _monitorCancellation?.Cancel();
        _optionalMods.Clear();
        GamePanel.Visibility = Visibility.Collapsed;
        UserChip.Visibility = Visibility.Collapsed;
        LoginPanel.Visibility = Visibility.Visible;
        ClearPassword();
        SetBusy(false);
        SetStatus(message, isError);
        PasswordInput.Focus();
    }

    private void ShowLoggedIn(string username)
    {
        UserNameText.Text = username;
        UserChip.Visibility = Visibility.Visible;
        LoginPanel.Visibility = Visibility.Collapsed;
        GamePanel.Visibility = Visibility.Visible;
    }

    private void SetLoginBusy(bool busy)
    {
        LoginButton.IsEnabled = !busy;
        UsernameTextBox.IsEnabled = !busy;
        ApiAddressTextBox.IsEnabled = !busy;
        PasswordInput.IsEnabled = !busy;
        PasswordPlainTextBox.IsEnabled = !busy;
        LoginProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.Content = busy ? "Подождите..." : "Войти";
    }

    private async Task<bool> EnsureForgeInstalledAsync(string java, string gameDirectory)
    {
        if (_gameLauncher.IsInstalled(gameDirectory))
            return true;

        var choice = MessageBox.Show(this,
            "В выбранной папке игры не найден Forge для Minecraft 1.20.1.\n\n" +
            "Чтобы продолжить, выберите официальный Forge Installer. В его окне нажмите Install client " +
            "и укажите эту папку игры:\n" + gameDirectory + "\n\n" +
            "После завершения установки лаунчер продолжит запуск Minecraft.",
            "Forge не установлен", MessageBoxButton.OKCancel, MessageBoxImage.Information);
        if (choice != MessageBoxResult.OK)
            return false;

        var dialog = new OpenFileDialog
        {
            Title = "Выбери официальный установщик Forge для Minecraft 1.20.1",
            Filter = "Forge installer (*.jar)|*.jar",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
            return false;

        SetStatus("Ожидание установки Forge. В окне установщика выбери Install client и нужную папку игры...", false);
        using var process = await Task.Run(() => _forgeInstaller.StartOfficialInstaller(java, dialog.FileName));
        await process.WaitForExitAsync();

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Установщик Forge завершился с кодом {process.ExitCode}.");

        if (!_gameLauncher.IsInstalled(gameDirectory))
            throw new InvalidOperationException(
                "Установщик завершился, но профиль Forge не найден в выбранной папке. " +
                "Проверь, что выбрал Install client и указал именно папку: " + gameDirectory);

        return true;
    }

    private async void InstallForgeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAuthenticated()) return;
        if (!TryGetGameSettings(out var java, out var gameDirectory)) return;

        var dialog = new OpenFileDialog
        {
            Title = "Выбери официальный установщик Forge для Minecraft 1.20.1",
            Filter = "Forge installer (*.jar)|*.jar",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true);
        try
        {
            SetStatus("Проверка Java и запуск установщика Forge...", false);
            // Java check and process start are blocking calls: keep them off the UI thread, otherwise the window freezes.
            var installerFile = dialog.FileName;
            using var process = await Task.Run(() => _forgeInstaller.StartOfficialInstaller(java, installerFile));
            SetStatus("Окно установщика Forge открыто (смотри панель задач, оно может быть за лаунчером). Выбери Install client и папку игры: " + gameDirectory, false);
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Установщик Forge завершился с кодом {process.ExitCode}.");

            var installed = _gameLauncher.IsInstalled(gameDirectory);
            SetStatus(installed
                ? "Профиль Forge 1.20.1 найден. Можно запускать игру."
                : "Установщик закрылся, но профиль Forge не найден в выбранной папке. Проверь Install client и путь игры.", !installed);
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось запустить/завершить установщик Forge: " + ex.Message, true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void DownloadForgeButton_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://files.minecraftforge.net/net/minecraftforge/forge/index_1.20.1.html",
            UseShellExecute = true
        });
    }

    private async void LaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureAuthenticated()) return;
        if (!TryGetGameSettings(out var java, out var gameDirectory)) return;

        var playerName = PlayerNameTextBox.Text.Trim();
        SetBusy(true);
        try
        {
            SaveOptionalModSelection();
            SetStatus("Синхронизация сборки и модов...", false);
            await _modsSynchronizer.SyncAsync(_accessToken ?? throw new InvalidOperationException("Session expired."),
                gameDirectory, _optionalMods.Where(mod => mod.IsSelected).Select(mod => mod.Id));
            SetStatus("Проверка установки Forge...", false);
            if (!await EnsureForgeInstalledAsync(java, gameDirectory))
            {
                SetBusy(false);
                SetStatus("Установка Forge отменена. Minecraft не запущен.", false);
                return;
            }

            SetStatus("Проверка Java и запуск игры...", false);
            var process = await Task.Run(() => _gameLauncher.Start(java, gameDirectory, playerName));
            _monitorCancellation?.Cancel();
            _monitorCancellation = new CancellationTokenSource();
            _ = MonitorGameProcessAsync(process, gameDirectory, _monitorCancellation.Token);
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Dispatcher.Invoke(() =>
            {
                SetBusy(false);
                SetStatus($"Minecraft завершил работу (код {process.ExitCode}).", process.ExitCode != 0);
                process.Dispose();
            });
            SetStatus("Minecraft запущен. Лаунчер можно свернуть.", false);
        }
        catch (LauncherApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            Logout("Сессия истекла или была отозвана. Войдите снова.", true);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            SetStatus("Не удалось запустить Minecraft: " + ex.Message, true);
        }
    }

    private async Task MonitorGameProcessAsync(Process process, string gameDirectory, CancellationToken cancellationToken)
    {
        try
        {
            var reported = new HashSet<string>(StringComparer.Ordinal);
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            while (!cancellationToken.IsCancellationRequested && !process.HasExited)
            {
                var findings = ProcessInjectionScanner.Scan(process).Concat(JarInjectionIndicatorScanner.Scan(gameDirectory));
                foreach (var finding in findings)
                {
                    var key = finding.Code + "|" + finding.ModulePath;
                    if (!reported.Add(key)) continue;
                    try
                    {
                        await _apiClient.ReportSecurityEventAsync(_accessToken ?? string.Empty, finding.Code,
                            new { finding.Message, finding.ModulePath, processId = process.Id }, cancellationToken);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
                    {
                        // Telemetry failure must not terminate Minecraft or block the player.
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Process inspection is best-effort telemetry. */ }
    }

    private void LoadOptionalMods(IEnumerable<AcIvllas.Protocol.ManagedModManifest> mods)
    {
        var selectionPath = GetOptionalSelectionPath();
        HashSet<Guid> selected;
        try
        {
            selected = File.Exists(selectionPath)
                ? JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllText(selectionPath)) ?? []
                : [];
        }
        catch (JsonException) { selected = []; }

        _optionalMods.Clear();
        foreach (var mod in mods.Where(item => item.Kind == "optional"))
            _optionalMods.Add(new ManagedOptionalMod(mod.Id, $"{mod.Name} ({mod.Version})", selected.Contains(mod.Id)));
        SaveOptionalModSelection();
    }

    private void SaveOptionalModSelection()
    {
        var path = GetOptionalSelectionPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var selected = _optionalMods.Where(mod => mod.IsSelected).Select(mod => mod.Id).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(selected));
    }

    private static string GetOptionalSelectionPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AcIvllasLauncher", "optional-mods.json");

    private bool TryGetGameSettings(out string java, out string gameDirectory)
    {
        java = JavaPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(java) || !File.Exists(java))
        {
            gameDirectory = string.Empty;
            SetStatus("Укажи существующий путь к java.exe.", true);
            return false;
        }
        if (!string.Equals(Path.GetFileName(java), "java.exe", StringComparison.OrdinalIgnoreCase))
        {
            gameDirectory = string.Empty;
            SetStatus("Нужен путь именно к java.exe, не javaw.exe.", true);
            return false;
        }
        return TryGetGameDirectory(out gameDirectory);
    }

    private bool TryGetGameDirectory(out string gameDirectory, bool showError = true)
    {
        var input = GameDirectoryTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(input))
        {
            gameDirectory = string.Empty;
            if (showError) SetStatus("Укажи папку Minecraft.", true);
            return false;
        }
        try
        {
            gameDirectory = Path.GetFullPath(input);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            gameDirectory = string.Empty;
            if (showError) SetStatus("Некорректная папка Minecraft: " + ex.Message, true);
            return false;
        }
    }

    private bool EnsureAuthenticated()
    {
        if (!string.IsNullOrWhiteSpace(_accessToken)) return true;
        SetStatus("Сначала войдите в аккаунт сервера.", true);
        return false;
    }

    private void SetBusy(bool busy)
    {
        InstallForgeButton.IsEnabled = !busy;
        DownloadForgeButton.IsEnabled = !busy;
        LaunchButton.IsEnabled = !busy;
        OptionalModsList.IsEnabled = !busy;
        LogoutButton.IsEnabled = !busy;
    }

    private void SetStatus(string message, bool isError, bool success = false, bool warning = false)
    {
        StatusTextBlock.Text = message;
        var key = isError ? "DangerBrush" : success ? "SuccessBrush" : warning ? null : "MutedBrush";
        var brush = key is null
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24))
            : (System.Windows.Media.Brush)FindResource(key);
        StatusDot.Fill = brush;
        StatusTextBlock.Foreground = isError || warning
            ? brush
            : (System.Windows.Media.Brush)FindResource("TextBrush");
    }

    private static string FindJavaExecutable()
    {
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var candidate = Path.Combine(javaHome, "bin", "java.exe");
            if (File.Exists(candidate)) return candidate;
        }

        var path = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        foreach (var directory in path)
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), "java.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return string.Empty;
    }

    protected override void OnClosed(EventArgs e)
    {
        _accessToken = null;
        _monitorCancellation?.Cancel();
        _monitorCancellation?.Dispose();
        _httpClient.Dispose();
        base.OnClosed(e);
    }
}
