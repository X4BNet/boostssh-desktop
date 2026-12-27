using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace BoostSSH.Kubernetes;

public sealed partial class KubernetesWindow
{
    private Func<ClusterSetup> ManualCluster(StackPanel form)
    {
        TextBox Add(StackPanel parent, string id, string caption, string hint, bool secret = false)
        {
            var field = secret ? SecretField(id, caption) : Field(id, caption, hint);
            field.FlowDirection = FlowDirection.LeftToRight;
            parent.Children.Add(Labeled(Label(caption), field));
            return field;
        }

        TextBox FromFile(StackPanel parent, string id, string caption, bool secret)
        {
            var field = Add(parent, id, caption, "", secret);
            if (!secret) { field.AcceptsReturn = true; field.MaxHeight = 65; }
            var choose = Button("Browse" + id, "Choose file…");
            var info = Label("");
            info.Classes.Add("danger");
            choose.Click += async (_, _) =>
            {
                try
                {
                    var files = await ((Window)TopLevel.GetTopLevel(parent)!).StorageProvider.OpenFilePickerAsync(new()
                    {
                        Title = caption, AllowMultiple = false
                    });
                    if (files.Count == 0) return;
                    await using var stream = await files[0].OpenReadAsync();
                    field.Text = (await ReadText(stream)).Trim();
                    info.Text = "";
                }
                catch (Exception) { info.Text = "Choose a UTF-8 text file up to 2 MiB."; }
            };
            parent.Children.Add(Row("Auto,*", choose, info));
            return field;
        }

        var display = Add(form, "ManualName", "Context name", "Production");
        var address = Add(form, "ManualServer", "Kubernetes API server", "https://api.example.org:6443");
        var space = Add(form, "ManualNamespace", "Namespace", "default");
        var auth = Combo("Authentication", "Authentication method");
        auth.ItemsSource = new[] { "Bearer token", "Client certificate", "OpenID Connect" };
        auth.SelectedIndex = 0;
        form.Children.Add(Labeled(Label("Authentication method"), auth));
        var bearer = new StackPanel { Spacing = 5 };
        var token = FromFile(bearer, "Token", "Bearer token", true);
        var pem = new StackPanel { Spacing = 5, IsVisible = false };
        var certificate = FromFile(pem, "Certificate", "Client certificate (PEM)", false);
        var key = FromFile(pem, "Key", "Private key (PEM)", true);
        key.AcceptsReturn = true;
        key.MaxHeight = 65;
        var keyPassword = Add(pem, "PrivateKeyPassphrase", "Private key passphrase (if encrypted)", "", true);
        var oidc = new StackPanel { Spacing = 5, IsVisible = false };
        oidc.Children.Add(Label("Your browser will open the first time you connect. Register a public client with a loopback redirect to http://127.0.0.1 at a dynamic port, path /callback."));
        var issuer = Add(oidc, "Issuer", "Issuer", "https://login.example.org");
        var client = Add(oidc, "ClientId", "Client ID", "");
        var scopes = Add(oidc, "Scopes", "Scopes", "");
        scopes.Text = "openid profile email offline_access";
        form.Children.Add(bearer);
        form.Children.Add(pem);
        form.Children.Add(oidc);
        form.Children.Add(Heading("Server verification"));
        var roots = FromFile(form, "CA", "CA certificate (PEM, blank for system trust)", false);
        var tls = Add(form, "TlsName", "TLS server name (optional)", "api.example.org");
        var insecure = Id(new CheckBox { Content = Label("Skip certificate verification for this profile. Anyone on the network could impersonate this server and read credentials.") },
            "Insecure", "Skip TLS certificate verification");
        form.Children.Add(insecure);
        auth.SelectionChanged += (_, _) =>
        {
            bearer.IsVisible = auth.SelectedIndex == 0;
            pem.IsVisible = auth.SelectedIndex == 1;
            oidc.IsVisible = auth.SelectedIndex == 2;
            if (oidc.IsVisible) insecure.IsChecked = false;
            insecure.IsVisible = !oidc.IsVisible;
        };

        static string? Optional(TextBox field) => string.IsNullOrWhiteSpace(field.Text) ? null : field.Text.Trim();
        static string? Encode(TextBox field) => Optional(field) is { } text ? Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) : null;
        static string Required(TextBox field, string caption) => Optional(field) ?? throw Invalid(field, "Enter " + caption + ".");
        return () =>
        {
            if (pem.IsVisible && (Optional(certificate) == null || Optional(key) == null))
                throw new InvalidDataException("Choose a client certificate and its private key.");
            var context = new ClusterContext(Required(display, "a context name"), Optional(space) ?? "default",
                Required(address, "an API server"), Encode(roots), bearer.IsVisible ? Required(token, "a bearer token") : null,
                pem.IsVisible ? Encode(certificate) : null, pem.IsVisible ? Encode(key) : null)
            {
                TlsName = Optional(tls),
                Insecure = insecure.IsChecked == true,
                Oidc = oidc.IsVisible ? new ClusterOidc(Required(issuer, "an HTTPS issuer"), Required(client, "a client ID"), Required(scopes, "scopes")) : null
            };
            return new(context, KeyPassword: pem.IsVisible ? keyPassword.Text : null, AllowUnverified: context.Insecure);
        };
    }
}
