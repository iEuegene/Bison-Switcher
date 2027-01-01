using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Kright.Native;
using Kright.Services;
using Xunit;

namespace Kright.Tests;

public class StableReleaseTests
{
    private const uint CtrlAlt = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;

    /// <summary>Right Alt+Г (the U key) types ґ, and Windows reports right Alt as Ctrl+Alt.</summary>
    [Fact]
    public void CaseHotkey_LeavesGheWithUpturnAlone()
    {
        var fresh = new AppSettings();
        Assert.NotEqual(0x55u, fresh.CaseVk);

        var old = new AppSettings { CaseModifiers = CtrlAlt, CaseVk = 0x55 };
        old.Migrate();
        Assert.Equal((fresh.CaseModifiers, fresh.CaseVk), (old.CaseModifiers, old.CaseVk));

        // Chosen by the user after the change, or a combo of their own: stays.
        old.CaseModifiers = CtrlAlt; old.CaseVk = 0x55;
        old.Migrate();
        Assert.Equal(0x55u, old.CaseVk);
        var own = new AppSettings { CaseModifiers = CtrlAlt, CaseVk = 0x51 };
        own.Migrate();
        Assert.Equal(0x51u, own.CaseVk);
    }

    [Theory]
    [InlineData("Бюджет - Google Таблицы - Google Chrome")]
    [InlineData("Budget - Google Tabellen - Brave")]
    [InlineData("Arkusz - Arkusze Google - Firefox")]
    public void GoogleSheets_InOtherLanguages(string title)
        => Assert.True(CaretWordFixer.IsSpreadsheet(title, "Chrome_WidgetWin_1", ""));

    [Theory]
    [InlineData("Привіт\t", true)]
    [InlineData("Привіт\tсвіт\r\n", true)]
    [InlineData("\t\tint ghbdsn", false)]
    [InlineData("просто ghbdsn ", false)]
    public void Cells_AreNotALine(string copied, bool cells)
        => Assert.Equal(cells, CaretWordFixer.LooksLikeCells(copied));

    /// <summary>A server that drops one connection half-way. The file must still come out whole.</summary>
    [Fact]
    public async Task Update_SurvivesADroppedConnection()
    {
        var data = new byte[5 << 20];
        new Random(1).NextBytes(data);
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int dropped = 0;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await server.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        try
                        {
                            var s = c.GetStream();
                            var reader = new StreamReader(s, Encoding.ASCII);
                            long from = 0, to = data.Length - 1;
                            bool range = false;
                            while (await reader.ReadLineAsync() is { Length: > 0 } line)
                            {
                                if (!line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                                var p = line[13..].Split('-');
                                (from, to, range) = (long.Parse(p[0]), long.Parse(p[1]), true);
                            }
                            int n = (int)(to - from + 1);
                            await s.WriteAsync(Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 {(range ? "206 Partial Content" : "200 OK")}\r\nAccept-Ranges: bytes\r\n" +
                                (range ? $"Content-Range: bytes {from}-{to}/{data.Length}\r\n" : "") +
                                $"Content-Length: {n}\r\nConnection: close\r\n\r\n"));
                            bool drop = range && from > 0 && Interlocked.Exchange(ref dropped, 1) == 0;
                            await s.WriteAsync(data.AsMemory((int)from, drop ? n / 2 : n));
                        }
                        catch (IOException) { } // the client has what it came for
                    }
                });
            }
        });
        string path = Path.GetTempFileName();
        try
        {
            await UpdateService.DownloadAsync($"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/setup.exe", path);
            Assert.Equal(1, dropped);
            Assert.Equal(data, await File.ReadAllBytesAsync(path));
        }
        finally { server.Stop(); File.Delete(path); }
    }
}
