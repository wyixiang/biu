namespace PersonalTunnel;

internal static class Startup
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--keep-tunnel", var value])
            return Guid.TryParseExact(value, "N", out var id) ? TunnelHandoff.Keep(id) : 1;

        var application = new App();
        application.InitializeComponent();
        return application.Run();
    }
}
