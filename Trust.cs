using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCChat;

/// <summary>The answer to "may this device connect?".</summary>
public enum Allow { No, Once, Always }

/// <summary>Who may connect without being asked, and this device's own identity, kept in one folder.
/// A device is known by a key it keeps and proves it holds, not by its name or address, which anyone can copy.</summary>
public sealed class Trust
{
    readonly string folder;
    readonly object gate = new();
    readonly Dictionary<string, string> devices = new(); // fingerprint → name
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    bool acceptAll;

    string DevicesFile => Path.Combine(folder, "trusted.json");
    string AllFile => Path.Combine(folder, "accept-all.txt");

    public Trust(string folder)
    {
        this.folder = folder;
        var keyFile = Path.Combine(folder, "identity.key");
        try { key.ImportPkcs8PrivateKey(File.ReadAllBytes(keyFile), out _); }
        catch
        {
            // None yet, or unreadable: a new one, so devices that trusted the old one ask again.
            key.GenerateKey(ECCurve.NamedCurves.nistP256);
            Save(keyFile, key.ExportPkcs8PrivateKey());
        }
        try
        {
            foreach (var (id, name) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(DevicesFile))!) devices[id] = name;
        }
        catch { } // nobody trusted yet
        acceptAll = File.Exists(AllFile);
    }

    /// <summary>Every device may connect without being asked.</summary>
    public bool AcceptAll
    {
        get => acceptAll;
        set
        {
            acceptAll = value;
            if (value) Save(AllFile, []);
            else try { File.Delete(AllFile); } catch { }
        }
    }

    /// <summary>The devices that are always accepted: fingerprint and name.</summary>
    public List<(string Id, string Name)> Devices { get { lock (gate) return devices.Select(d => (d.Key, d.Value)).OrderBy(d => d.Value).ToList(); } }

    public bool Has(string id) { lock (gate) return devices.ContainsKey(id); }

    public void Add(string id, string name)
    {
        lock (gate) { devices[id] = name; SaveDevices(); }
    }

    public void Forget(string id)
    {
        lock (gate) { devices.Remove(id); SaveDevices(); }
    }

    void SaveDevices() => Save(DevicesFile, JsonSerializer.SerializeToUtf8Bytes(devices));

    void Save(string file, byte[] data)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(file, data);
        }
        catch { } // nowhere to save it: it still works until the app closes
    }

    // The proof covers the certificate of the device being connected to, so it is no use to anyone else.
    static byte[] Signed(string certificate, string token) => Encoding.UTF8.GetBytes($"PC-Chat hello\0{certificate}\0{token}");

    /// <summary>This device's public key, and the proof that it holds the private one.</summary>
    internal (string Key, string Proof) Prove(string certificate, string token)
    {
        lock (gate)
            return (Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                Convert.ToBase64String(key.SignData(Signed(certificate, token), HashAlgorithmName.SHA256)));
    }

    /// <summary>The fingerprint of the key, if the proof is good; null for older versions, which send none.</summary>
    internal static string? Check(string? publicKey, string? proof, string certificate, string token)
    {
        if (publicKey == null || proof == null) return null;
        try
        {
            var bytes = Convert.FromBase64String(publicKey);
            using var other = ECDsa.Create();
            other.ImportSubjectPublicKeyInfo(bytes, out _);
            return other.VerifyData(Signed(certificate, token), Convert.FromBase64String(proof), HashAlgorithmName.SHA256)
                ? Convert.ToHexString(SHA256.HashData(bytes)) : null;
        }
        catch { return null; }
    }
}
