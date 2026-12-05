using System.Globalization;
using System.Text.Json;
using Arcanist.Core.Application;
using Arcanist.Extensibility;

namespace Arcanist.YouTube;

/// <summary>
/// The extension's settings in Arcanist's admin panel (Extensions › YouTube Audio), described for the panel to draw:
/// the tools and their updates, what users may bring and how, and the server's YouTube cookies.
/// </summary>
public sealed class YouTubeAdminPage(ToolManager tools, SettingsStore settings, CookieStore cookies, YtDlp ytDlp, DownloadQueue queue, ResponsibleUse terms)
    : IExtensionAdminPage
{
    public async Task<AdminPage> GetAsync(AdminPageContext context, CancellationToken cancellationToken)
    {
        var t = Texts.For(context.Language);
        var current = settings.Current;
        var toolBlocks = new List<AdminBlock>();
        var missing = new List<string>();
        foreach (var kind in Enum.GetValues<ToolKind>())
        {
            var status = await tools.StatusAsync(kind, cancellationToken);
            var name = kind == ToolKind.YtDlp ? "yt-dlp" : "Deno";
            if (!status.Installed)
                missing.Add(t.ToolItem(kind));
            toolBlocks.Add(status.Installed
                ? AdminBlock.Status(name,
                    status.UpdateAvailable ? t.UpdateTo(status.Version!, status.Latest!) : $"{status.Version} · {t.Source(status.Source)}",
                    status.UpdateAvailable ? AdminTone.Warning : AdminTone.Good)
                : AdminBlock.Status(name, t.Missing, AdminTone.Bad));
        }

        var ffmpeg = await ytDlp.FfmpegAsync(cancellationToken);
        toolBlocks.Add(AdminBlock.Status("ffmpeg", ffmpeg is null ? t.NoFfmpeg : t.FfmpegFromArcanist, ffmpeg is null ? AdminTone.Warning : AdminTone.Good));

        var formats = Enum.GetValues<AudioFormat>().Select(f => new AdminOption(f.ToString(), t.Format(f))).ToList();
        // The responsible use notice first, until this administrator has read and accepted it; then at the end.
        var accepted = terms.Accepted(context.UserId);
        if (!accepted)
            terms.Shown(context.UserId);
        var notice = new AdminSection("terms", t.TermsTitle, t.TermsIntro, t.Terms.Select(line => AdminBlock.Notice(line, AdminTone.Warning)).ToList(),
            accepted ? null : [new AdminAction("acceptTerms", t.AcceptTerms, AdminActionStyle.Primary)]);
        return new AdminPage(
        [
            .. accepted ? Array.Empty<AdminSection>() : [notice],
            new AdminSection("tools", t.ToolsTitle, t.ToolsHelp, toolBlocks,
            [
                new AdminAction("install", t.Install, AdminActionStyle.Primary),
                new AdminAction("check", t.Check),
            ]),
            new AdminSection("settings", t.SettingsTitle, null,
            [
                AdminBlock.Field("otherSites", t.OtherSites, AdminFieldType.TextArea, string.Join('\n', current.OtherSites), t.OtherSitesHelp,
                    placeholder: "soundcloud.com\nbandcamp.com"),
                AdminBlock.Field("defaultFormat", t.DefaultFormat, AdminFieldType.Select, current.DefaultFormat.ToString(), options: formats),
                AdminBlock.Field("videoHeight", t.VideoHeight, AdminFieldType.Select, current.VideoHeight.ToString(CultureInfo.InvariantCulture), t.VideoHeightHelp,
                    options: YouTubeSettings.VideoHeights.Select(h => new AdminOption(h.ToString(CultureInfo.InvariantCulture), Texts.Height(h))).ToList()),
                AdminBlock.Field("videoCompatible", t.VideoCompatible, AdminFieldType.Switch, current.VideoCompatible, t.VideoCompatibleHelp),
                AdminBlock.Field("concurrency", t.Concurrency, AdminFieldType.Number, current.Concurrency, min: 1, max: YouTubeSettings.MaxConcurrency),
                AdminBlock.Field("maxItems", t.MaxItems, AdminFieldType.Number, current.MaxItems, t.MaxItemsHelp, min: 1, max: YouTubeSettings.MaxItemsLimit),
                AdminBlock.Field("autoUpdate", t.AutoUpdate, AdminFieldType.Switch, current.AutoUpdate, t.AutoUpdateHelp),
            ]),
            new AdminSection("cookies", t.CookiesTitle, t.CookiesHelp,
            [
                AdminBlock.Status(t.CookiesState, cookies.Present ? t.CookiesSaved : t.CookiesNone, cookies.Present ? AdminTone.Good : AdminTone.Neutral),
                AdminBlock.Field("cookies", t.CookiesField, AdminFieldType.TextArea, "", t.CookiesFieldHelp, placeholder: "# Netscape HTTP Cookie File"),
            ], cookies.Present ? [new AdminAction("removeCookies", t.RemoveCookies, AdminActionStyle.Destructive, t.RemoveCookiesConfirm)] : null),
            .. accepted ? [notice] : Array.Empty<AdminSection>(),
        ])
        {
            // Offered by the panel right after installing the extension, with the administrator's consent.
            Setup = missing.Count == 0 ? null : new AdminSetup(t.SetupTitle, t.SetupDescription, missing, "install", t.InstallNow),
        };
    }

    public Task<AdminPageResult> SaveAsync(AdminPageContext context, IReadOnlyDictionary<string, JsonElement> values, CancellationToken cancellationToken)
    {
        var t = Texts.For(context.Language);
        var current = settings.Current;
        string? Text(string key) => values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        int? Number(string key) => values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        var format = current.DefaultFormat;
        if (Text("defaultFormat") is { } chosen && !Enum.TryParse(chosen, out format))
            return Task.FromResult(AdminPageResult.Failed(t.Invalid, new Dictionary<string, string> { ["defaultFormat"] = t.Invalid }));
        var saved = new YouTubeSettings(
            Text("otherSites") is { } sites ? sites.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : current.OtherSites,
            Number("concurrency") ?? current.Concurrency,
            values.TryGetValue("autoUpdate", out var update) && update.ValueKind is JsonValueKind.True or JsonValueKind.False ? update.GetBoolean() : current.AutoUpdate,
            Number("maxItems") ?? current.MaxItems,
            format,
            Text("videoHeight") is { } height && int.TryParse(height, CultureInfo.InvariantCulture, out var h) ? h : current.VideoHeight,
            values.TryGetValue("videoCompatible", out var compatible) && compatible.ValueKind is JsonValueKind.True or JsonValueKind.False ? compatible.GetBoolean() : current.VideoCompatible).Normalized();
        settings.Save(saved);
        queue.Wake();

        // Cookies only when some were pasted: empty keeps those there are.
        if (Text("cookies") is { Length: > 0 } text)
        {
            try
            {
                cookies.Save(text);
            }
            catch (ExtensionException)
            {
                return Task.FromResult(AdminPageResult.Failed(t.InvalidCookies, new Dictionary<string, string> { ["cookies"] = t.InvalidCookies }));
            }
        }

        return Task.FromResult(AdminPageResult.Done(t.Saved));
    }

    public async Task<AdminPageResult> RunAsync(AdminPageContext context, string action, IReadOnlyDictionary<string, JsonElement> values,
        CancellationToken cancellationToken)
    {
        var t = Texts.For(context.Language);
        switch (action)
        {
            case "install":
                try
                {
                    foreach (var kind in Enum.GetValues<ToolKind>())
                        await tools.InstallAsync(kind, cancellationToken);
                    return AdminPageResult.Done(t.Installed);
                }
                catch (ArcanistException e)
                {
                    return AdminPageResult.Failed(t.InstallFailed(e.Code));
                }
            case "check":
                foreach (var kind in Enum.GetValues<ToolKind>())
                    await tools.LatestAsync(kind, cancellationToken);
                return AdminPageResult.Done(t.Checked);
            case "acceptTerms":
                return terms.Accept(context.UserId) ? AdminPageResult.Done(t.TermsAccepted) : AdminPageResult.Failed(t.TermsTooSoon);
            case "removeCookies":
                cookies.Remove();
                return AdminPageResult.Done(t.CookiesRemoved);
            default:
                return AdminPageResult.Failed(t.Invalid);
        }
    }

    /// <summary>The page's words, in Spanish or English.</summary>
    private sealed record Texts(bool Es)
    {
        public static Texts For(string language) => new(language == "es");

        private string S(string es, string en) => Es ? es : en;

        public string ToolsTitle => S("Herramientas", "Tools");
        public string ToolsHelp => S("yt-dlp trae el audio y Deno le permite leer YouTube por completo. Se bajan de sus releases oficiales, comprobadas con su SHA-256.",
            "yt-dlp brings the audio and Deno lets it read YouTube fully. They come from their official releases, checked against their SHA-256.");
        public string Missing => S("No instalado", "Not installed");
        public string NoFfmpeg => S("No disponible: solo se guarda el audio original", "Not available: only the original audio is saved");
        public string FfmpegFromArcanist => S("El de Arcanist", "Arcanist's");
        public string UpdateTo(string version, string latest) => S($"{version} · hay una nueva: {latest}", $"{version} · {latest} is out");
        public string Source(ToolSource? source) => source switch
        {
            ToolSource.Installed => S("instalado por la extensión", "installed by the extension"),
            ToolSource.Configured => S("ruta configurada", "configured path"),
            _ => S("del sistema", "from the system"),
        };
        public string Install => S("Instalar o actualizar", "Install or update");
        public string SetupTitle => S("Instalar las herramientas de YouTube Audio", "Install YouTube Audio's tools");
        public string SetupDescription => S(
            "Para traer audio, la extensión necesita estos programas. Se descargan de sus publicaciones oficiales, se comprueban con su SHA-256 y se guardan en la carpeta de la extensión; se actualizan solos si lo permites en sus ajustes.",
            "To bring audio, the extension needs these programs. They are downloaded from their official releases, checked with their SHA-256 and kept in the extension's folder; they update by themselves if its settings allow.");
        public string InstallNow => S("Instalar ahora", "Install now");
        public string ToolItem(ToolKind kind) => kind == ToolKind.YtDlp
            ? S("yt-dlp: trae el audio (github.com/yt-dlp/yt-dlp)", "yt-dlp: brings the audio (github.com/yt-dlp/yt-dlp)")
            : S("Deno: le permite leer YouTube por completo (github.com/denoland/deno)", "Deno: lets it read YouTube fully (github.com/denoland/deno)");
        public string Check => S("Buscar actualizaciones", "Check for updates");
        public string Installed => S("Herramientas al día", "Tools up to date");
        public string InstallFailed(string code) => S($"No se pudieron instalar ({code})", $"They could not be installed ({code})");
        public string Checked => S("Comprobado", "Checked");

        public string SettingsTitle => S("Qué y cómo se descarga", "What is downloaded and how");
        public string OtherSites => S("Otros sitios permitidos", "Other sites allowed");
        public string OtherSitesHelp => S("Además de YouTube y YouTube Music, uno por línea (yt-dlp sabe leer cientos).",
            "Besides YouTube and YouTube Music, one per line (yt-dlp reads hundreds).");
        public string DefaultFormat => S("Formato que se sugiere", "Format suggested");
        public string Format(AudioFormat format) => format switch
        {
            AudioFormat.Original => S("Original (sin convertir)", "Original (not converted)"),
            _ => format.ToString().ToUpperInvariant(),
        };
        public string VideoHeight => S("Calidad de los videoclips", "Quality of music videos");
        public string VideoHeightHelp => S("La que se usa cuando el usuario la deja en «la del servidor». Más alta pesa mucho más (un UHD, varias veces un 1080p).",
            "Used when the user leaves it to the server. Higher weighs much more (UHD, several times 1080p).");
        public string VideoCompatible => S("Videoclips en formatos compatibles (H.264 o HEVC)", "Music videos in compatible formats (H.264 or HEVC)");
        public string VideoCompatibleHelp => S("Se ven en todos los reproductores, también en Apple TV, que no admite AV1 ni VP9. YouTube los tiene hasta 1080p: para 1440p o 4K, apágalo.",
            "Every player shows them, Apple TV too, which takes neither AV1 nor VP9. YouTube has them up to 1080p: for 1440p or 4K, switch it off.");
        public static string Height(int height) => height switch
        {
            2160 => "2160p (4K UHD)",
            1440 => "1440p (QHD)",
            1080 => "1080p (Full HD)",
            720 => "720p (HD)",
            _ => $"{height}p",
        };
        public string Concurrency => S("Descargas a la vez", "Downloads at a time");
        public string MaxItems => S("Máximo de canciones por enlace", "Most songs per link");
        public string MaxItemsHelp => S("Un canal puede tener miles.", "A channel can have thousands.");
        public string AutoUpdate => S("Actualizar yt-dlp y Deno solos", "Update yt-dlp and Deno by themselves");
        public string AutoUpdateHelp => S("Una vez al día: YouTube cambia a menudo y un yt-dlp viejo deja de funcionar.",
            "Once a day: YouTube changes often and an old yt-dlp stops working.");

        public string CookiesTitle => S("Cookies de YouTube del servidor", "The server's YouTube cookies");
        public string CookiesHelp => S("Si YouTube pide a este servidor «confirmar que no es un bot», pega el cookies.txt de una sesión (exportado desde un navegador). Cada usuario puede poner las suyas en la app; las suyas ganan.",
            "If YouTube asks this server to \"confirm you are not a bot\", paste the cookies.txt of a session (exported from a browser). Each user can add their own in the app; theirs win.");
        public string CookiesState => S("Estado", "State");
        public string CookiesSaved => S("Guardadas (cifradas)", "Saved (encrypted)");
        public string CookiesNone => S("Ninguna", "None");
        public string CookiesField => S("Pegar cookies.txt", "Paste cookies.txt");
        public string CookiesFieldHelp => S("Nunca se muestran de vuelta. Déjalo vacío para conservar las que hay.", "They are never shown back. Leave it empty to keep those there are.");
        public string RemoveCookies => S("Quitar las cookies", "Remove the cookies");
        public string RemoveCookiesConfirm => S("Las descargas volverán a hacerse sin sesión.", "Downloads will go without a session again.");
        public string CookiesRemoved => S("Cookies quitadas", "Cookies removed");
        public string InvalidCookies => S("No parece un cookies.txt de YouTube.", "That does not look like a YouTube cookies.txt.");

        public string TermsTitle => S("Uso responsable", "Responsible use");
        public string TermsIntro => S("Léelo antes de usar la extensión. Tus usuarios lo aceptan en la app la primera vez que la abren.",
            "Read it before using the extension. Your users accept it in the app the first time they open it.");
        public IReadOnlyList<string> Terms => Es ? ResponsibleUseText.Spanish : ResponsibleUseText.English;
        public string AcceptTerms => S("Lo he leído y lo acepto", "I have read it and accept it");
        public string TermsAccepted => S("Gracias: el aviso queda al final de esta página.", "Thank you: the notice stays at the end of this page.");
        public string TermsTooSoon => S("Tómate unos segundos para leerlo antes de aceptarlo.", "Take a few seconds to read it before accepting it.");

        public string Saved => S("Ajustes guardados", "Settings saved");
        public string Invalid => S("Valor no válido", "Invalid value");
    }
}
