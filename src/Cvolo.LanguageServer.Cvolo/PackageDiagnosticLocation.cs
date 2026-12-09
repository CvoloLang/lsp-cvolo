using System.Xml;
using System.Xml.Linq;
using Cvolo.LanguageServer.Core.Diagnostics;
using Cvolo.LanguageServer.Core.Documents;

namespace Cvolo.LanguageServer.Cvolo;

/// <summary>
/// Maps package failures to the saved project manifest. Transitive failures
/// without a matching direct reference belong to the Project element.
/// </summary>
internal sealed class PackageDiagnosticLocation(DocumentUri uri, string text, XElement root)
{
    public DocumentUri Uri { get; } = uri;

    public string Text { get; } = text;

    public static bool TryRead(string projectRoot, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PackageDiagnosticLocation? manifest)
    {
        manifest = null;
        try
        {
            var paths = Directory.GetFiles(projectRoot, "*.cvlproj");
            if (paths.Length != 1 || !DocumentUri.TryCreate(paths[0], out var uri))
                return false;

            var text = File.ReadAllText(paths[0]);
            var root = XDocument.Parse(text, LoadOptions.SetLineInfo).Root;
            if (root is null)
                return false;

            manifest = new PackageDiagnosticLocation(uri, text, root);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return false;
        }
    }

    public TextSpan FindPackage(string packageId)
    {
        var element = root.Descendants().FirstOrDefault(item =>
            item.Name.LocalName == "PackageReference"
            && string.Equals((string?)item.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase)) ?? root;
        var info = (IXmlLineInfo)element;
        var index = new LineIndex(Text);
        if (info.HasLineInfo() && index.TryGetOffset(new TextPosition(info.LineNumber - 1, info.LinePosition - 1), out int offset))
        {
            return new TextSpan(offset, element.Name.LocalName.Length);
        }

        return new TextSpan(0, 0);
    }
}
