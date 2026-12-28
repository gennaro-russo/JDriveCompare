using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JDriveCompare.Core.Models;
using JDriveCompare.Core.Sources;

namespace JDriveCompare.Core.Analysis;

/// <summary>
/// Impronte (hash) già calcolate leggendo i file: un video verificato non va riletto finché
/// percorso, dimensione e data di modifica restano gli stessi.
/// </summary>
public sealed class HashCache
{
    public const string FileName = "impronte.json";
    private readonly string _file;
    private readonly Dictionary<string, string> _d = new();

    public HashCache(string dir)
    {
        _file = Path.Combine(dir, FileName);
        try
        {
            if (File.Exists(_file)) _d = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
    }

    private static string? Key(Location loc, FileEntry f, string type)
    {
        if (f.ModTime is not { } t || f.Size <= 0) return null; // senza data non si può sapere se il file è cambiato
        // il telefono è riconosciuto dal nome: l'identificativo USB può cambiare con la porta
        var src = loc.Source is PhoneUsbSource ? "usb:" + loc.Source.DisplayName : loc.Source.Id;
        var native = string.Join(",", f.Hashes.Where(h => h.Key != type && loc.Source.IsRemote && loc.Source is not PhoneUsbSource)
            .OrderBy(h => h.Key).Select(h => h.Key + "=" + h.Value));
        var raw = $"{type}|{src}|{PathUtil.Combine(loc.Root, f.Path)}|{f.Size}|{t.UtcTicks}|{native}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32];
    }

    /// <summary>Altri dati ricavati leggendo il file (es. la data di scatto).</summary>
    public string? Get(Location loc, FileEntry f, string what) => Key(loc, f, what) is { } k ? _d.GetValueOrDefault(k) : null;

    /// <summary>Assegna l'impronta se è già nota.</summary>
    public bool TryFill(Location loc, FileEntry f, string type)
    {
        if (f.Hashes.ContainsKey(type)) return true;
        if (Key(loc, f, type) is not { } k || !_d.TryGetValue(k, out var h)) return false;
        f.Hashes[type] = h;
        return true;
    }

    /// <summary>Da chiamare prima di aggiungere l'impronta al file.</summary>
    public void Put(Location loc, FileEntry f, string type, string hash)
    {
        if (Key(loc, f, type) is { } k) _d[k] = hash;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_d));
            File.Move(_file + ".tmp", _file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
