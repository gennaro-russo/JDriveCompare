using System.IO;
using JDriveCompare.Core.Sources;
using MediaDevices;

namespace JDriveCompare.Windows;

/// <summary>Telefoni collegati via USB, letti con Windows Portable Devices (MTP).</summary>
internal sealed class MtpPhone(string deviceId, string name) : IPhoneConnector
{
    public string DeviceId => deviceId;
    public string Name => name;

    public static List<MtpPhone> Find()
    {
        var res = new List<MtpPhone>();
        foreach (var d in MediaDevice.GetDevices())
            using (d)
            {
                var n = new[] { d.FriendlyName, d.Description, "Telefono USB" }.First(x => !string.IsNullOrWhiteSpace(x));
                res.Add(new MtpPhone(d.DeviceId, n));
            }
        return res;
    }

    /// <summary>Percorso di DCIM (cambia con la lingua e la marca), o null se il telefono è bloccato o non è un telefono.</summary>
    public string? FindDcim()
    {
        using var s = Connect();
        foreach (var storage in s.Folders(""))
            if (s.Folders(storage).FirstOrDefault(f => f.Equals("DCIM", StringComparison.OrdinalIgnoreCase)) is { } d)
                return storage + "/" + d;
        return null;
    }

    public IPhoneSession Connect(bool write = false)
    {
        var dev = MediaDevice.GetDevices().FirstOrDefault(d => d.DeviceId == deviceId)
                  ?? throw new IOException("telefono scollegato");
        try
        {
            if (write) dev.Connect(MediaDeviceAccess.GenericRead | MediaDeviceAccess.GenericWrite, MediaDeviceShare.Read);
            else dev.Connect(MediaDeviceAccess.GenericRead, MediaDeviceShare.Read);
        }
        catch { dev.Dispose(); throw; }
        return new Session(dev);
    }

    private sealed class Session(MediaDevice dev) : IPhoneSession
    {
        private static string Mtp(string p) => @"\" + p.Trim('/').Replace('/', '\\');

        public IEnumerable<string> Folders(string path) =>
            dev.GetDirectoryInfo(Mtp(path)).EnumerateDirectories().Select(d => d.Name).ToList();

        public IEnumerable<PhoneFile> Files(string path) =>
            dev.GetDirectoryInfo(Mtp(path)).EnumerateFiles().Select(f => new PhoneFile(
                PathUtil.Combine(path, f.Name), (long)f.Length,
                f.LastWriteTime is { } t && t.Year > 1980 ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Local)) : null,
                f.PersistentUniqueId)).ToList();

        public Stream Open(PhoneFile file) => dev.GetFileInfo(Mtp(file.Path)).OpenRead();

        public void Delete(PhoneFile file)
        {
            var f = dev.GetFileInfo(Mtp(file.Path));
            if ((long)f.Length != file.Size) throw new IOException("il file è cambiato");
            dev.DeleteFile(Mtp(file.Path));
        }

        public bool Exists(string path) => dev.FileExists(Mtp(path));

        public void Dispose()
        {
            try { dev.Disconnect(); } catch (Exception) { }
            dev.Dispose();
        }
    }
}
