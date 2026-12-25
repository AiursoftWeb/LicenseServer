using System.Text;
using System.Xml.Linq;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.LicenseServer.Controllers;

[LimitPerMin]
public class SeoController : Controller
{
    private static readonly XNamespace SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";

    private static readonly (string Path, string ChangeFreq, string Priority)[] StaticPages =
    [
        ("/", "weekly", "0.9"),
        ("/Buy", "weekly", "1.0")
    ];

    [HttpGet("/robots.txt")]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any)]
    public IActionResult Robots()
    {
        var baseUrl = GetPublicBaseUrl();
        var sb = new StringBuilder();
        sb.AppendLine("User-agent: *");
        sb.AppendLine("Allow: /");
        sb.AppendLine("Disallow: /Account/");
        sb.AppendLine("Disallow: /Manage/");
        sb.AppendLine("Disallow: /Dashboard/");
        sb.AppendLine("Disallow: /Users/");
        sb.AppendLine("Disallow: /Roles/");
        sb.AppendLine("Disallow: /Permissions/");
        sb.AppendLine("Disallow: /GlobalSettings/");
        sb.AppendLine("Disallow: /Jobs/");
        sb.AppendLine("Disallow: /System/");
        sb.AppendLine("Disallow: /Culture/");
        sb.AppendLine("Disallow: /MyLicenses/");
        sb.AppendLine("Disallow: /MySupport/");
        sb.AppendLine("Disallow: /Licenses/");
        sb.AppendLine("Disallow: /CommerceAdmin/");
        sb.AppendLine("Disallow: /SupportAdmin/");
        sb.AppendLine("Disallow: /Archive/");
        sb.AppendLine("Disallow: /api/");
        sb.AppendLine();
        sb.AppendLine($"Sitemap: {baseUrl}/sitemap.xml");
        return Content(sb.ToString(), "text/plain", Encoding.UTF8);
    }

    [HttpGet("/sitemap.xml")]
    [ResponseCache(Duration = 1800, Location = ResponseCacheLocation.Any)]
    public IActionResult Sitemap()
    {
        var baseUrl = GetPublicBaseUrl();
        var urlset = new XElement(SitemapNamespace + "urlset");

        foreach (var (path, changeFreq, priority) in StaticPages)
        {
            urlset.Add(new XElement(
                SitemapNamespace + "url",
                new XElement(SitemapNamespace + "loc", $"{baseUrl}{path}"),
                new XElement(SitemapNamespace + "changefreq", changeFreq),
                new XElement(SitemapNamespace + "priority", priority)));
        }

        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), urlset);
        return Content(document.Declaration + Environment.NewLine + document.Root, "application/xml", Encoding.UTF8);
    }

    private string GetPublicBaseUrl()
    {
        var host = Request.Host.Value;
        if (string.IsNullOrWhiteSpace(host) ||
            string.Equals(host, "licenses.anduinos.com", StringComparison.OrdinalIgnoreCase))
        {
            return "https://licenses.anduinos.com";
        }

        var scheme = string.IsNullOrWhiteSpace(Request.Scheme) ? "https" : Request.Scheme;
        return $"{scheme}://{host}";
    }
}
