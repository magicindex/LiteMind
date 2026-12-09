using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LiteMind.Client.Core;

namespace LiteMind.Client.App;

/// <summary>
/// 客户端连接服务器前的账号认证窗口：输入服务端账号的用户名+密码，
/// 登录失败时留在窗口内显示错误并允许重试；取消则中止连接。
/// ShowDialog 返回服务端登录结果（取消返回 null）。
/// </summary>
public sealed class ClientLoginWindow : Window
{
    private readonly Func<string, string, string, Task<LoginResult>> _loginAsync;
    private readonly TextBox _serverUrlBox;
    private readonly TextBox _userBox;
    private readonly TextBox _pwdBox;
    private readonly CheckBox _remember;
    private readonly TextBlock _errorTb;
    private readonly Button _loginBtn;
    private readonly Button _cancelBtn;
    private bool _busy;

    /// <summary>用户勾选「记住我」则持久化会话令牌，下次连接免弹窗。</summary>
    public bool RememberMe => _remember.IsChecked == true;

    /// <summary>用户在认证窗中填写/确认的服务器地址（关闭后读取）。</summary>
    public string ServerUrl => (_serverUrlBox.Text ?? "").Trim();

    public ClientLoginWindow(string serverUrl, string lastUsername,
        Func<string, string, string, Task<LoginResult>> loginAsync)
    {
        _loginAsync = loginAsync;

        Title = "连接服务器 · 身份认证";
        Icon = AppIcons.Window;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var heading = new TextBlock
        {
            Text = "连接服务器需要认证",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };
        var hint = new TextBlock
        {
            Text = "请输入该服务器上已创建的账号与密码。",
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = new SolidColorBrush(Color.Parse("#66756D"))
        };
        var serverLabel = new TextBlock
        {
            Text = "服务器地址",
            FontSize = 12,
            Margin = new Thickness(0, 14, 0, 4),
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };
        _serverUrlBox = new TextBox
        {
            Text = serverUrl ?? "",
            Height = 36,
            Watermark = "http://ip:端口"
        };

        var userLabel = new TextBlock
        {
            Text = "用户名",
            FontSize = 12,
            Margin = new Thickness(0, 14, 0, 4),
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };
        _userBox = new TextBox
        {
            Text = lastUsername ?? "",
            Height = 36,
            Watermark = "请输入用户名"
        };

        var pwdLabel = new TextBlock
        {
            Text = "密码",
            FontSize = 12,
            Margin = new Thickness(0, 10, 0, 4),
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };
        _pwdBox = new TextBox
        {
            Height = 36,
            PasswordChar = '•',
            Watermark = "请输入密码"
        };
        _pwdBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _ = DoLoginAsync();
            }
        };

        _remember = new CheckBox
        {
            Content = "记住我（下次连接免输入）",
            Margin = new Thickness(0, 10, 0, 0),
            IsChecked = true,
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };

        _errorTb = new TextBlock
        {
            FontSize = 12,
            Margin = new Thickness(0, 10, 0, 0),
            Foreground = new SolidColorBrush(Color.Parse("#B91C1C")),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        _cancelBtn = new Button { Content = "取消", Classes = { "btn", "btn-ghost" } };
        _cancelBtn.Click += (_, _) => Close(null);
        _loginBtn = new Button { Content = "登录", Classes = { "btn", "btn-primary" } };
        _loginBtn.Click += (_, _) => _ = DoLoginAsync();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        buttons.Children.Add(_cancelBtn);
        buttons.Children.Add(_loginBtn);

        var panel = new StackPanel();
        panel.Children.Add(heading);
        panel.Children.Add(hint);
        panel.Children.Add(serverLabel);
        panel.Children.Add(_serverUrlBox);
        panel.Children.Add(userLabel);
        panel.Children.Add(_userBox);
        panel.Children.Add(pwdLabel);
        panel.Children.Add(_pwdBox);
        panel.Children.Add(_remember);
        panel.Children.Add(_errorTb);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(22), Child = panel };

        Opened += (_, _) =>
        {
            if (string.IsNullOrEmpty(_serverUrlBox.Text))
            {
                _serverUrlBox.Focus();
            }
            else if (string.IsNullOrEmpty(_userBox.Text))
            {
                _userBox.Focus();
            }
            else
            {
                _pwdBox.Focus();
            }
        };
    }

    private async Task DoLoginAsync()
    {
        if (_busy)
        {
            return;
        }
        var serverUrl = (_serverUrlBox.Text ?? "").Trim();
        if (serverUrl.Length == 0)
        {
            ShowError("请输入服务器地址");
            _serverUrlBox.Focus();
            return;
        }
        var username = (_userBox.Text ?? "").Trim();
        var password = _pwdBox.Text ?? "";
        if (username.Length == 0)
        {
            ShowError("请输入用户名");
            _userBox.Focus();
            return;
        }
        if (password.Length == 0)
        {
            ShowError("请输入密码");
            _pwdBox.Focus();
            return;
        }

        _busy = true;
        SetBusy(true);
        HideError();
        try
        {
            var result = await _loginAsync(serverUrl, username, password);
            if (result.Ok)
            {
                Close(result);
                return;
            }
            ShowError(string.IsNullOrEmpty(result.Error) ? "用户名或密码不正确" : result.Error);
            _pwdBox.Text = "";
            _pwdBox.Focus();
        }
        catch (Exception ex)
        {
            ShowError("无法连接服务器：" + ex.Message);
        }
        finally
        {
            _busy = false;
            SetBusy(false);
        }
    }

    private void ShowError(string message)
    {
        _errorTb.Text = message;
        _errorTb.IsVisible = true;
    }

    private void HideError() => _errorTb.IsVisible = false;

    private void SetBusy(bool busy)
    {
        _loginBtn.IsEnabled = !busy;
        _cancelBtn.IsEnabled = !busy;
        _serverUrlBox.IsEnabled = !busy;
        _userBox.IsEnabled = !busy;
        _pwdBox.IsEnabled = !busy;
        _remember.IsEnabled = !busy;
        _loginBtn.Content = busy ? "登录中…" : "登录";
    }
}
