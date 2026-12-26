namespace MultiSessionManager;

/// <summary>
/// 진입점. 보통은 WPF 앱을 띄우고, <c>--vault-mcp</c> 로 불리면 창 없이 vault MCP 서버만 돌린다.
/// 서버를 따로 배포하지 않으려고 실행 파일 하나가 두 일을 한다(단일 파일 게시본에서도 그대로 된다).
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && (args[0] == Vault.VaultOptions.Flag || args[0] == Vault.VaultOptions.EnvFlag))
            return Vault.VaultMcpServer.Main(args);
        if (args.Length > 0 && (args[0] == Delegation.DelegateMcpServer.Flag || args[0] == Delegation.DelegateMcpServer.EnvFlag))
            return Delegation.DelegateMcpServer.Main(args);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
