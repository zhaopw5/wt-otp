using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Wtop.Gui;

internal sealed class WorkspaceView : WebView2
{
    private const string Page = "https://workspace.invalid/index.html";
    public bool SupportsTitleDrag { get; private set; }
    private readonly Dictionary<string, string> _assets = Assembly.GetExecutingAssembly()
        .GetManifestResourceNames().Where(n => n.StartsWith("Workspace/"))
        .ToDictionary(n => "/" + n[10..].Replace('\\', '/'));

    public async Task InitializeAsync(Action<string> receive, Action failed)
    {
        AllowExternalDrop = false;
        var data = Path.GetFullPath(Path.Combine(ProfileStore.HomeDir, "WebView2"));
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: data);
        await EnsureCoreWebView2Async(environment);
        var core = CoreWebView2;
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        try
        {
            settings.IsNonClientRegionSupportEnabled = true;
            SupportsTitleDrag = settings.IsNonClientRegionSupportEnabled;
        }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException
            or System.Runtime.InteropServices.COMException)
        {
            SupportReport.Note("frame", "native", error: ex);
        }
        bool navigated = false;
        core.NavigationStarting += (_, e) =>
        {
            e.Cancel = e.Uri != Page || navigated;
            if (!e.Cancel) navigated = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.ProcessFailed += (_, e) =>
        {
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                or CoreWebView2ProcessFailedKind.RenderProcessExited)
                BeginInvoke(failed);
        };
        core.NavigationCompleted += (_, e) => { if (!e.IsSuccess) BeginInvoke(failed); };
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) =>
        {
            var uri = new Uri(e.Request.Uri);
            if (uri.GetLeftPart(UriPartial.Authority) != "https://workspace.invalid"
                || !_assets.TryGetValue(uri.AbsolutePath, out var resource) || e.Request.Method != "GET")
            {
                e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
                return;
            }
            string mime = Path.GetExtension(resource) switch {
                ".html" => "text/html", ".js" => "text/javascript", ".css" => "text/css", _ => "text/plain" };
            var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
            e.Response = environment.CreateWebResourceResponse(stream, 200, "OK",
                $"Content-Type: {mime}; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n");
        };
        core.WebMessageReceived += (_, e) =>
        {
            if (e.Source != Page || IsDisposed) return;
            string message = e.WebMessageAsJson;
            // Leave the WebView callback before opening any modal dialog.
            if (message.Length <= 512 * 1024) BeginInvoke(() => receive(message));
        };
        core.Navigate(Page);
    }

    public void Send(object message)
    {
        if (!IsDisposed && CoreWebView2?.Source == Page)
            CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }
}
