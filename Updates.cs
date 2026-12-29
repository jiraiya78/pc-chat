using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace PCChat;

/// <summary>A released file: what GitHub says it is, to check the download against.</summary>
public sealed record Release(Version Version, string Url, long Size, string Sha256);

/// <summary>Gets new versions from GitHub. Only when the button is pressed: the app never does it by itself.</summary>
public static class Updates
{
    const string Ours = "https://github.com/jiraiya78/pc-chat/releases/";
    public const string Page = Ours + "latest";
    public const string Exe = "PC-Chat.exe", Apk = "PC-Chat.apk";

    static HttpClient Client(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PC-Chat"); // GitHub refuses requests without one
        return http;
    }

    /// <summary>Throws when it can't be found out (no internet, or GitHub says no).</summary>
    public static async Task<Release> Latest(string file)
    {
        using var http = Client(TimeSpan.FromSeconds(10));
        using var json = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/jiraiya78/pc-chat/releases/latest"));
        var root = json.RootElement;
        var version = Version.Parse(root.GetProperty("tag_name").GetString()!.TrimStart('v'));
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != file) continue;
            var url = asset.GetProperty("browser_download_url").GetString()!;
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() ?? "" : "";
            if (!url.StartsWith(Ours, StringComparison.Ordinal) || !digest.StartsWith("sha256:")) break;
            return new Release(version, url, asset.GetProperty("size").GetInt64(), digest[7..]);
        }
        throw new InvalidDataException($"Release {version} has no {file} that can be checked.");
    }

    /// <summary>Downloads to the path; nothing is left there unless it is exactly the released file.</summary>
    public static async Task Download(Release release, string path, Action<double> progress)
    {
        bool good = false;
        try
        {
            using var http = Client(Timeout.InfiniteTimeSpan);
            using var response = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var from = await response.Content.ReadAsStreamAsync();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var to = File.Create(path))
            {
                var buffer = new byte[1 << 17];
                long done = 0;
                while (true)
                {
                    using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    int n = await from.ReadAsync(buffer, stall.Token);
                    if (n == 0) break;
                    if ((done += n) > release.Size) break;
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n));
                    progress((double)done / release.Size);
                }
                if (done != release.Size) throw new IOException("The download was cut short.");
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded file is not the released one.");
            good = true;
        }
        finally { if (!good) try { File.Delete(path); } catch { } }
    }
}
