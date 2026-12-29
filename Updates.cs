using System.Net.Http;
using System.Text.Json;

namespace PCChat;

/// <summary>Asks GitHub for the newest release. Only when the button is pressed: the app never does it by itself.</summary>
public static class Updates
{
    const string Releases = "https://github.com/jiraiya78/pc-chat/releases/latest";
    public const string Exe = Releases + "/download/PC-Chat.exe";
    public const string Apk = Releases + "/download/PC-Chat.apk";

    /// <summary>Throws when it can't be found out (no internet, or GitHub says no).</summary>
    public static async Task<Version> Latest()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PC-Chat"); // GitHub refuses requests without one
        using var release = JsonDocument.Parse(await http.GetStringAsync("https://api.github.com/repos/jiraiya78/pc-chat/releases/latest"));
        return Version.Parse(release.RootElement.GetProperty("tag_name").GetString()!.TrimStart('v'));
    }
}
