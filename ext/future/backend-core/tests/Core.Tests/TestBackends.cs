using Fufucode.Core;
using Fufucode.Extensions.Claude;
using Fufucode.Extensions.Codex;
using Fufucode.Extensions.Dsh;
using Fufucode.Pi;

internal static class TestBackends
{
    public static ExternalBackends All { get; } = CreateAll();

    private static ExternalBackends CreateAll()
    {
        var backends = new ExternalBackends();
        backends.Rpc.Add("backend.pi", new RpcBackend(BackendId.Pi, spec => new PiRpcClientFactory(spec)));
        backends.Rpc.Add("backend.omp", new RpcBackend(BackendId.Omp, spec => new PiRpcClientFactory(spec)));
        backends.Sessions.Add("backend.claude", new ClaudeSessionFactory());
        backends.Sessions.Add("backend.codex", new CodexSessionFactory());
        backends.Sessions.Add("backend.dsh", new DshSessionFactory());
        return backends;
    }
}
