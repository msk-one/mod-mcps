using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace ModHostingMcp.Adapters.ModDb;

/// <param name="Kind">One of hidden, text, textarea, select, multiselect, checkbox, radio, file, submit.</param>
public sealed record ModDbFormField(
    string Name,
    string Kind,
    IReadOnlyList<string> Values,
    IReadOnlyList<(string Value, string Text)> Options,
    int? MaxLength,
    bool Required)
{
    /// <summary>A disabled control, or one inside a disabled fieldset. A browser does not send it.</summary>
    public bool Disabled { get; init; }
}

/// <param name="Refused">True only when ModDB answered 2xx with the same form again and its error tooltip, so it
/// rejected the post and created nothing. False with <c>Success</c> false means the result was not recognized
/// and the post may have gone through.</param>
public sealed record ModDbPostOutcome(
    bool Success,
    bool AwaitingAuthorisation,
    IReadOnlyList<string> Errors,
    Uri FinalUrl,
    bool Refused);

/// <summary>
/// A ModDB web form read from a page: its fields with current values, the form hash,
/// the upload URL and the length and file limits the page's inline scripts enforce.
/// </summary>
public sealed partial record ModDbForm(
    string Name,
    Uri Action,
    string FormHash,
    IReadOnlyList<ModDbFormField> Fields,
    Uri? UploadUrl,
    IReadOnlyDictionary<string, (int Min, int Max)> TextLimits,
    IReadOnlyDictionary<string, (long MaxKb, IReadOnlyList<string> Extensions)> FileLimits)
{
    [GeneratedRegex(@"handleUpload\(\{uploadUrl:\s*""([^""]+)""")]
    private static partial Regex UploadUrlRegex();

    [GeneratedRegex(@"#(\w+)""\)\.formCounter\((\d+),\s*(\d+)")]
    private static partial Regex FormCounterRegex();

    [GeneratedRegex(@"#(\w+)""\)\.validateFile\((\d+),\s*""([^""]*)""\)")]
    private static partial Regex ValidateFileRegex();

    /// <summary>Returns null when the page has no form with that name, as for a signed-out page.</summary>
    public static ModDbForm? Parse(string html, Uri pageUrl, string formName)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var formNode = doc.DocumentNode.SelectSingleNode($"//form[@name='{formName}']");
        if (formNode is null)
        {
            return null;
        }

        var action = pageUrl;
        var actionAttr = formNode.GetAttributeValue("action", "");
        if (actionAttr.Length > 0 && Uri.TryCreate(pageUrl, HtmlEntity.DeEntitize(actionAttr), out var resolved))
        {
            action = resolved;
        }

        var fields = new List<ModDbFormField>();
        foreach (var node in formNode.SelectNodes(".//input | .//select | .//textarea") ?? Enumerable.Empty<HtmlNode>())
        {
            var name = HtmlEntity.DeEntitize(node.GetAttributeValue("name", ""));
            if (name.Length == 0)
            {
                continue;
            }

            var required = node.Attributes.Contains("required");
            var maxLength = int.TryParse(node.GetAttributeValue("maxlength", ""), out var ml) ? ml : (int?)null;
            ModDbFormField? field;
            switch (node.Name)
            {
                case "textarea":
                    field = new ModDbFormField(name, "textarea", [TextareaValue(node)], [], maxLength, required);
                    break;
                case "select":
                    field = ReadSelect(node, name, required);
                    break;
                default:
                    var type = node.GetAttributeValue("type", "text").ToLowerInvariant();
                    var value = HtmlEntity.DeEntitize(node.GetAttributeValue("value", ""));
                    switch (type)
                    {
                        case "checkbox" or "radio":
                            // A browser sends "on" for a checked box or radio button that has no value attribute.
                            var sent = node.Attributes.Contains("value") ? value : "on";
                            var isChecked = node.Attributes.Contains("checked");
                            field = new ModDbFormField(name, type, isChecked ? [sent] : [], [(sent, sent)], maxLength, required);
                            break;
                        case "file":
                            field = new ModDbFormField(name, "file", [], [], null, required);
                            break;
                        case "submit":
                            field = new ModDbFormField(name, "submit", [value], [], null, false);
                            break;
                        case "hidden":
                            field = new ModDbFormField(name, "hidden", [value], [], maxLength, required);
                            break;
                        case "button" or "image" or "reset":
                            field = null;
                            break;
                        default:
                            field = new ModDbFormField(name, "text", [value], [], maxLength, required);
                            break;
                    }

                    break;
            }

            if (field is not null)
            {
                fields.Add(field with { Disabled = IsDisabled(node) });
            }
        }

        var formHash = fields.FirstOrDefault(f => f.Name == "formhash")?.Values.FirstOrDefault() ?? "";
        var prefix = formName.EndsWith("form", StringComparison.Ordinal) ? formName[..^4] : formName;

        Uri? uploadUrl = null;
        var uploadMatch = UploadUrlRegex().Match(html);
        if (uploadMatch.Success && Uri.TryCreate(uploadMatch.Groups[1].Value, UriKind.Absolute, out var parsedUpload))
        {
            uploadUrl = parsedUpload;
        }

        var textLimits = new Dictionary<string, (int Min, int Max)>();
        foreach (Match m in FormCounterRegex().Matches(html))
        {
            if (FieldName(m.Groups[1].Value, prefix) is { } field)
            {
                textLimits[field] = (int.Parse(m.Groups[3].Value), int.Parse(m.Groups[2].Value));
            }
        }

        var fileLimits = new Dictionary<string, (long MaxKb, IReadOnlyList<string> Extensions)>();
        foreach (Match m in ValidateFileRegex().Matches(html))
        {
            if (FieldName(m.Groups[1].Value, prefix) is { } field)
            {
                var extensions = m.Groups[3].Value.Split('|', StringSplitOptions.RemoveEmptyEntries);
                fileLimits[field] = (long.Parse(m.Groups[2].Value), extensions);
            }
        }

        return new ModDbForm(formName, action, formHash, fields, uploadUrl, textLimits, fileLimits);
    }

    /// <summary>Hex SHA-256 over the sorted name=value lines of every editable field, ignoring formhash.</summary>
    public string Fingerprint()
    {
        var lines = new List<string>();
        foreach (var field in Fields)
        {
            if (field.Kind is "file" or "submit" || field.Name == "formhash")
            {
                continue;
            }

            if (field.Values.Count == 0)
            {
                lines.Add($"{field.Name}=");
            }

            lines.AddRange(field.Values.Select(v => $"{field.Name}={v}"));
        }

        lines.Sort(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))).ToLowerInvariant();
    }

    /// <summary>The submit button this flow presses: the form name without "form", such as "mods" for modsform.</summary>
    public string SubmitName => Name.EndsWith("form", StringComparison.Ordinal) ? Name[..^4] : Name;

    /// <summary>
    /// Current values in document order, as a browser sends them when this form's own submit button is pressed:
    /// one pair per selected option, without files, unchecked boxes, disabled controls or other submit buttons.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> RoundTripValues()
    {
        var pairs = new List<KeyValuePair<string, string>>();
        var submitted = false;
        foreach (var field in Fields)
        {
            if (field.Kind == "file" || field.Disabled)
            {
                continue;
            }

            if (field.Kind == "submit")
            {
                if (field.Name != SubmitName || submitted)
                {
                    continue;
                }

                submitted = true;
            }

            foreach (var value in field.Values)
            {
                pairs.Add(new KeyValuePair<string, string>(field.Name, value));
            }
        }

        return pairs;
    }

    /// <summary>Reads the page a form post returned.</summary>
    public static ModDbPostOutcome ParsePostResult(ModDbPage page, string formName)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(page.Html);

        var formStillThere = doc.DocumentNode.SelectSingleNode($"//form[@name='{formName}']") is not null;
        var tooltip = doc.DocumentNode.SelectSingleNode(
            "//div[contains(concat(' ', normalize-space(@class), ' '), ' tooltip ') and contains(concat(' ', normalize-space(@class), ' '), ' errortooltip ')]");
        // ModDB shows "is currently awaiting authorisation" in the same red tooltip on the new item's own page.
        // That notice, on a page without the form, is a success; any other tooltip is an error.
        if (tooltip is not null && !formStillThere
            && Clean(tooltip).Contains("is currently awaiting authorisation", StringComparison.OrdinalIgnoreCase))
        {
            tooltip = null;
        }

        var errors = new List<string>();
        if (tooltip is not null)
        {
            var items = tooltip.SelectNodes(".//ul/li");
            if (items is not null)
            {
                errors.AddRange(items.Select(Clean).Where(t => t.Length > 0));
            }
            else if (tooltip.SelectSingleNode(".//p") is { } single)
            {
                errors.Add(Clean(single));
            }
            else if (Clean(tooltip) is { Length: > 0 } text)
            {
                errors.Add(text);
            }
        }

        var awaiting = page.Html.Contains("is currently awaiting authorisation", StringComparison.OrdinalIgnoreCase);
        var hasFileToggle = doc.DocumentNode.SelectSingleNode("//a[@id='downloadmirrorstoggle']") is not null;
        var statusOk = (int)page.Status is >= 200 and < 300;
        var isFileForm = formName == "downloadsform";
        var looksDone = isFileForm ? hasFileToggle : !formStillThere;
        // An error tooltip always means refused, even on a page that also mentions awaiting authorisation.
        // A non-file form also "disappears" on a guest or permission page, so those need the signed-in member
        // markup and no permission notice before the missing form counts as done.
        var signedInResult = isFileForm
            || (ModDbSession.ParseSignedInMember(page.Html) is not null
                && !page.Html.Contains("You do not have permission", StringComparison.OrdinalIgnoreCase));
        var success = statusOk && tooltip is null && signedInResult && (looksDone || awaiting);
        if (!success && errors.Count == 0)
        {
            errors.Add(statusOk
                ? "ModDB returned a page that is not a recognized result for this form."
                : $"ModDB answered with HTTP {(int)page.Status}.");
        }

        // A failed post returns the form again with the tooltip. A tooltip on any other page is not a refusal.
        var refused = statusOk && tooltip is not null && formStillThere;
        return new ModDbPostOutcome(success, awaiting && success, errors, page.FinalUrl, refused);
    }

    private static string Clean(HtmlNode node) =>
        Regex.Replace(HtmlEntity.DeEntitize(node.InnerText), @"\s+", " ").Trim();

    /// <summary>True for a disabled control or one inside a disabled fieldset, which a browser leaves out of the post.</summary>
    private static bool IsDisabled(HtmlNode node) =>
        node.Attributes.Contains("disabled")
        || node.Ancestors("fieldset").Any(f => f.Attributes.Contains("disabled"));

    private static string? FieldName(string id, string prefix) =>
        id.Length > prefix.Length && id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : null;

    private static string TextareaValue(HtmlNode node)
    {
        var text = HtmlEntity.DeEntitize(node.InnerText);
        return text.StartsWith("\r\n", StringComparison.Ordinal) ? text[2..] : text.StartsWith('\n') ? text[1..] : text;
    }

    private static ModDbFormField ReadSelect(HtmlNode node, string name, bool required)
    {
        var multiple = node.Attributes.Contains("multiple");
        var options = new List<(string Value, string Text)>();
        var selected = new List<(string Value, bool Disabled)>();
        string? firstEnabled = null;
        foreach (var option in node.SelectNodes(".//option") ?? Enumerable.Empty<HtmlNode>())
        {
            var text = Clean(option);
            var value = option.Attributes.Contains("value") ? HtmlEntity.DeEntitize(option.GetAttributeValue("value", "")) : text;
            var disabled = option.Attributes.Contains("disabled");
            options.Add((value, text));
            if (!disabled)
            {
                firstEnabled ??= value;
            }

            if (option.Attributes.Contains("selected"))
            {
                selected.Add((value, disabled));
            }
        }

        // A browser selects the last selected option of a single select, or the first enabled option when none
        // is. It never sends a disabled option, even a selected one.
        if (!multiple)
        {
            if (selected.Count > 1)
            {
                selected = [selected[^1]];
            }
            else if (selected.Count == 0 && firstEnabled is not null)
            {
                selected.Add((firstEnabled, false));
            }
        }

        return new ModDbFormField(
            name, multiple ? "multiselect" : "select", [.. selected.Where(o => !o.Disabled).Select(o => o.Value)], options, null, required);
    }
}
