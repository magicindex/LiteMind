using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace LiteMind.Client.App;

/// <summary>赞助页面：展示微信 / 支付宝收款二维码与赞助说明。</summary>
public sealed class SponsorWindow : Window
{
    private const string RepoUrl = "https://github.com/magicindex/LiteMind";

    public SponsorWindow()
    {
        Title = "赞助弱机智能";
        Icon = AppIcons.Window;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.Parse("#F3F6F4"));

        var title = new TextBlock
        {
            Text = "赞助弱机智能",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#14201A"))
        };

        var intro = new TextBlock
        {
            Text = "LiteMind 完全免费开源（GPL-3.0），赞助全部用于服务器与域名、测试设备以及后续开发。赞助完全自愿，不影响任何功能的使用。",
            FontSize = 12,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            Foreground = new SolidColorBrush(Color.Parse("#4B5B52"))
        };

        var methods = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            Margin = new Thickness(0, 16, 0, 0)
        };
        var wechat = BuildQrCard("微信", "#07C160", "sponsor-wechat.png");
        wechat.Margin = new Thickness(0, 0, 7, 0);
        var alipay = BuildQrCard("支付宝", "#1677FF", "sponsor-alipay.png");
        alipay.Margin = new Thickness(7, 0, 0, 0);
        Grid.SetColumn(alipay, 1);
        methods.Children.Add(wechat);
        methods.Children.Add(alipay);

        var note = new TextBlock
        {
            Text = "扫码后按需输入金额即可。若二维码图片尚未替换，请把收款码保存为 Assets/sponsor-wechat.png 与 Assets/sponsor-alipay.png 后重新打包。",
            FontSize = 11,
            Margin = new Thickness(0, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
            Foreground = new SolidColorBrush(Color.Parse("#7A8B82"))
        };

        var repoButton = new Button { Content = "打开项目主页", Classes = { "btn", "btn-ghost" } };
        repoButton.Click += async (_, _) =>
        {
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher != null)
            {
                await launcher.LaunchUriAsync(new Uri(RepoUrl));
            }
        };
        var closeButton = new Button { Content = "关闭", Classes = { "btn", "btn-primary" } };
        closeButton.Click += (_, _) => Close();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        buttons.Children.Add(repoButton);
        buttons.Children.Add(closeButton);

        var panel = new StackPanel();
        panel.Children.Add(title);
        panel.Children.Add(intro);
        panel.Children.Add(methods);
        panel.Children.Add(note);
        panel.Children.Add(buttons);
        Content = new Border { Padding = new Thickness(24), Child = panel };
    }

    /// <summary>单个收款码卡片；资源缺省时显示占位提示，避免页面空白。</summary>
    private static Border BuildQrCard(string app, string accent, string assetName)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock
        {
            Text = app + "收款码",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Color.Parse(accent))
        });

        var image = TryLoadImage(assetName);
        if (image != null)
        {
            stack.Children.Add(new Image
            {
                Source = image,
                Width = 150,
                MaxHeight = 205,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        else
        {
            stack.Children.Add(new Border
            {
                Width = 176,
                Height = 176,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.Parse("#F1F6F3")),
                BorderBrush = new SolidColorBrush(Color.Parse("#D3E2DA")),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "二维码图片待放入\nAssets/" + assetName,
                    FontSize = 11,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.Parse("#8A9A92"))
                }
            });
        }

        stack.Children.Add(new TextBlock
        {
            Text = "打开" + app + "扫一扫",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = new SolidColorBrush(Color.Parse("#7A8B82"))
        });

        return new Border
        {
            Padding = new Thickness(14),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.Parse("#FCFDFC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#E1E8E4")),
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }

    private static IImage? TryLoadImage(string name)
    {
        try
        {
            var uri = new Uri("avares://LiteMind.Client.App/Assets/" + name);
            if (!AssetLoader.Exists(uri))
            {
                return null;
            }
            using var stream = AssetLoader.Open(uri);
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }
}
