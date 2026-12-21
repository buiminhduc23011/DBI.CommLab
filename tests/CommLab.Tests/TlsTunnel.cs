using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CommLab.Tests;

// Schannel needs a persisted server key on this Windows host. Use an independent
// OpenSSL server, never install a cert or create a key in a Windows profile.
internal sealed class TlsTunnel : IAsyncDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("commlab-tls-");
    private Process? _process;

    public async Task<int> Open(X509Certificate2 certificate, RSA key, int brokerPort, CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "cert.pem"), certificate.ExportCertificatePem(), token);
        await File.WriteAllTextAsync(Path.Combine(_dir.FullName, "key.pem"), key.ExportPkcs8PrivateKeyPem(), token);
        var info = new ProcessStartInfo("python")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = _dir.FullName,
            ArgumentList = { "-I", "-B", Path.Combine(AppContext.BaseDirectory, "mqtt-tls.py"), brokerPort.ToString() }
        };
        _process = Process.Start(info) ?? throw new IOException("TLS proxy did not start.");
        var line = await _process.StandardOutput.ReadLineAsync(token);
        if (!int.TryParse(line, out var port) || port is < 1 or > 65535)
            throw new IOException("TLS proxy unavailable. Python 3.10+ with ssl is required.");
        File.Delete(Path.Combine(_dir.FullName, "key.pem"));
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_process is not { } process) return;
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
        }
        finally { _dir.Delete(recursive: true); }
    }
}
