using System.Runtime.CompilerServices;
using Xunit;

namespace JDriveCompare.Tests;

public class AndroidStartPageTests
{
    [Fact]
    public void BlazorMustNotAutostart_OnAndroid()
    {
        var html = File.ReadAllText(Path.Combine(Here(), "..", "..", "src", "JDriveCompare", "wwwroot", "index.html"));
        Assert.Contains("src=\"_framework/blazor.webview.js\" autostart=\"false\"", html);
    }
    private static string Here([CallerFilePath] string p = "") => Path.GetDirectoryName(p)!;
}
