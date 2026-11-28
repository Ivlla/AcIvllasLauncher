using System.Net.Http;
using System.Windows;
using AcIvllas.Launcher.Core;

namespace AcIvllas.Launcher;

public partial class MainWindow : Window
{
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly LauncherApiClient _apiClient;
    private string? _accessToken;

    public MainWindow()
    {
        InitializeComponent();
        _apiClient = new LauncherApiClient(_httpClient);
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var username = UsernameTextBox.Text.Trim();
        var password = PasswordInput.Password;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            SetStatus("Укажите логин и пароль.", isError: true);
            return;
        }

        if (!Uri.TryCreate(ApiAddressTextBox.Text.Trim(), UriKind.Absolute, out var apiAddress))
        {
            SetStatus("Укажите корректный адрес API.", isError: true);
            return;
        }

        LoginButton.IsEnabled = false;
        SetStatus("Выполняется вход...", isError: false);

        try
        {
            var login = await _apiClient.LoginAsync(apiAddress, username, password);
            _accessToken = login.AccessToken;
            PasswordInput.Clear();
            SetStatus($"Вход выполнен. Сессия действует до {login.ExpiresAt.LocalDateTime:g}.", isError: false);
        }
        catch (HttpRequestException ex)
        {
            _accessToken = null;
            SetStatus(ex.Message, isError: true);
        }
        catch (TaskCanceledException)
        {
            _accessToken = null;
            SetStatus("Превышено время ожидания ответа API.", isError: true);
        }
        catch (Exception ex)
        {
            _accessToken = null;
            SetStatus($"Не удалось выполнить вход: {ex.Message}", isError: true);
        }
        finally
        {
            PasswordInput.Clear();
            LoginButton.IsEnabled = true;
        }
    }

    private void SetStatus(string message, bool isError)
    {
        StatusTextBlock.Text = message;
        StatusTextBlock.Foreground = isError
            ? System.Windows.Media.Brushes.OrangeRed
            : System.Windows.Media.Brushes.LightGray;
    }

    protected override void OnClosed(EventArgs e)
    {
        _accessToken = null;
        _httpClient.Dispose();
        base.OnClosed(e);
    }
}
