using JDriveCompare.UI;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace JDriveCompare.App;

public class MainPage : ContentPage
{
    public MainPage()
    {
        var web = new BlazorWebView { HostPage = "wwwroot/index.html" };
        web.RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = typeof(Routes) });
        Content = web;
    }
}
