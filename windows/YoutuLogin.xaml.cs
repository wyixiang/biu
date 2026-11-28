using Microsoft.Web.WebView2.Core;
using System.IO;
using System.Windows;

namespace PersonalTunnel;

public partial class YoutuLogin : Window
{
    bool closed;
    public string? Subscription { get; private set; }

    public YoutuLogin()
    {
        InitializeComponent();
        Closed += (_, _) => { closed = true; Browser.Dispose(); };
    }

    async void Start(object sender, RoutedEventArgs args)
    {
        Loaded -= Start;
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(CoreSession.Home, "YoutuWebView"));
            if (closed) return;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await Browser.EnsureCoreWebView2Async(environment, options);
            if (closed) return;
            var view = Browser.CoreWebView2;
            view.Settings.IsPasswordAutosaveEnabled = false;
            view.Settings.IsGeneralAutofillEnabled = false;
            view.NavigationStarting += (_, e) =>
            {
                if (YoutuPortal.IsPortal(e.Uri)) return;
                e.Cancel = true;
                if (e.IsUserInitiated && PortalVisible()) TakeSubscription(e.Uri);
            };
            view.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated && PortalVisible() && TakeSubscription(e.Uri)) return;
                if (e.IsUserInitiated && PortalVisible() && YoutuPortal.IsPortal(e.Uri)) view.Navigate(e.Uri);
            };
            view.LaunchingExternalUriScheme += (_, e) =>
            {
                e.Cancel = true;
                if (e.IsUserInitiated && PortalVisible() && YoutuPortal.IsPortal(e.InitiatingOrigin))
                    TakeSubscription(e.Uri);
            };
            view.Navigate(YoutuPortal.Login.AbsoluteUri);
        }
        catch
        {
            if (!closed) Instructions.Text = "无法启动官网登录页。请检查 Microsoft Edge WebView2，或粘贴 ClashMeta 订阅链接。";
        }
    }

    bool PortalVisible() => YoutuPortal.IsPortal(Browser.CoreWebView2.Source);

    bool TakeSubscription(string value)
    {
        if (Subscription is not null) return true;
        Subscription = YoutuPortal.SubscriptionFrom(value);
        if (Subscription is null) return false;
        Dispatcher.BeginInvoke(() => { if (!closed) DialogResult = true; });
        return true;
    }
}
