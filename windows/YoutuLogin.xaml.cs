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
            options.ProfileName = "YoutuLogin";
            options.IsInPrivateModeEnabled = true;
            await Browser.EnsureCoreWebView2Async(environment, options);
            if (closed) return;
            var view = Browser.CoreWebView2;
            view.Settings.IsPasswordAutosaveEnabled = false;
            view.Settings.IsGeneralAutofillEnabled = false;
            await view.Profile.ClearBrowsingDataAsync();
            if (closed) return;
            view.NavigationStarting += (_, e) =>
            {
                if (YoutuPortal.IsPortal(e.Uri)) return;
                e.Cancel = true;
                if (e.IsUserInitiated && PortalVisible()) TakeSubscription(YoutuPortal.SubscriptionFrom(e.Uri));
            };
            view.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated && PortalVisible() && TakeSubscription(YoutuPortal.SubscriptionFrom(e.Uri))) return;
                if (e.IsUserInitiated && PortalVisible() && YoutuPortal.IsPortal(e.Uri)) view.Navigate(e.Uri);
            };
            view.LaunchingExternalUriScheme += (_, e) =>
            {
                e.Cancel = true;
                if (e.IsUserInitiated && PortalVisible() && YoutuPortal.IsPortal(e.InitiatingOrigin))
                    TakeSubscription(YoutuPortal.SubscriptionFrom(e.Uri));
            };
            try
            {
                await view.AddScriptToExecuteOnDocumentCreatedAsync(YoutuPortal.ObserveDashboard);
                if (closed) return;
                view.WebMessageReceived += (_, e) =>
                {
                    if (closed || !YoutuPortal.IsDashboard(e.Source) || !YoutuPortal.IsDashboard(view.Source)) return;
                    string message;
                    try { message = e.TryGetWebMessageAsString(); }
                    catch (ArgumentException) { return; }
                    if (message.StartsWith(YoutuPortal.MessagePrefix, StringComparison.Ordinal))
                        TakeSubscription(YoutuPortal.SubscriptionAddress(message[YoutuPortal.MessagePrefix.Length..]));
                };
            }
            catch when (!closed)
            {
                Instructions.Text = "登录后，在首页的「订阅与导入」选择电脑软件，再点 ClashMeta 的「一键导入」。";
            }
            if (closed) return;
            view.Navigate(YoutuPortal.Login.AbsoluteUri);
        }
        catch
        {
            if (!closed) Instructions.Text = "无法启动官网登录页。请检查 Microsoft Edge WebView2，或粘贴 ClashMeta 订阅链接。";
        }
    }

    bool PortalVisible() => YoutuPortal.IsPortal(Browser.CoreWebView2.Source);

    bool TakeSubscription(string? address)
    {
        if (closed || address is null) return false;
        if (Subscription is not null) return true;
        Subscription = address;
        Dispatcher.BeginInvoke(() => { if (!closed) DialogResult = true; });
        return true;
    }
}
