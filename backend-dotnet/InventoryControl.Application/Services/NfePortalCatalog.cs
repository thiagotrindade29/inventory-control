using System.Globalization;
using System.Net;

namespace InventoryControl.Application.Services;

public sealed record NfePortal(string UfCode, string Uf, string Name, string ConsultationUrl)
{
    public string Host => new Uri(ConsultationUrl).IdnHost;
}

/// <summary>
/// Restringe consultas externas a portais oficiais. O QR de cada nota continua
/// sendo a melhor fonte para a URL exata publicada pelo emissor.
/// </summary>
public static class NfePortalCatalog
{
    private static readonly IReadOnlyDictionary<string, NfePortal> ByUfCode = new Dictionary<string, NfePortal>
    {
        ["12"] = new("12", "AC", "Acre", "https://www.sefaznet.ac.gov.br/nfce/consulta"),
        ["27"] = new("27", "AL", "Alagoas", "https://nfce.sefaz.al.gov.br/consultaNFCe.htm"),
        ["16"] = new("16", "AP", "Amapá", "https://www.sefaz.ap.gov.br/sate/seg/SEGf_AcessarFuncao.jsp?cdFuncao=FIS_1261"),
        ["13"] = new("13", "AM", "Amazonas", "https://sistemas.sefaz.am.gov.br/nfceweb/formConsulta.do"),
        ["29"] = new("29", "BA", "Bahia", "https://nfe.sefaz.ba.gov.br/servicos/nfce/Modulos/Geral/NFCEC_consulta_chave_acesso.aspx"),
        ["23"] = new("23", "CE", "Ceará", "https://nfce.sefaz.ce.gov.br/pages/ShowNFCe.html"),
        ["53"] = new("53", "DF", "DF", "https://www.fazenda.df.gov.br/nfce/consulta"),
        ["32"] = new("32", "ES", "Espírito Santo", "https://app.sefaz.es.gov.br/ConsultaNFCe"),
        ["52"] = new("52", "GO", "Goiás", "https://nfeweb.sefaz.go.gov.br/nfeweb/sites/nfce/danfeNFCe"),
        ["21"] = new("21", "MA", "Maranhão", "https://www.nfce.sefaz.ma.gov.br/portal/consultarNFCe.jsp"),
        ["51"] = new("51", "MT", "Mato Grosso", "https://www.sefaz.mt.gov.br/nfce/consultanfce"),
        ["50"] = new("50", "MS", "Mato Grosso do Sul", "https://www.dfe.ms.gov.br/nfce/consulta"),
        ["31"] = new("31", "MG", "Minas Gerais", "https://portalsped.fazenda.mg.gov.br/portalnfce"),
        ["15"] = new("15", "PA", "Pará", "https://appnfc.sefa.pa.gov.br/portal/view/consultas/nfce/consultanfce.seam"),
        ["25"] = new("25", "PB", "Paraíba", "https://www.receita.pb.gov.br/nfce"),
        ["41"] = new("41", "PR", "Paraná", "https://www.fazenda.pr.gov.br/nfce/consulta"),
        ["26"] = new("26", "PE", "Pernambuco", "https://nfce.sefaz.pe.gov.br/nfce-web/consultarNFCe"),
        ["22"] = new("22", "PI", "Piauí", "https://www.sefaz.pi.gov.br/nfce"),
        ["33"] = new("33", "RJ", "Rio de Janeiro", "https://www4.fazenda.rj.gov.br/consultaNFCe/QRCode"),
        ["24"] = new("24", "RN", "Rio Grande do Norte", "https://nfce.set.rn.gov.br/consultarNFCe.aspx"),
        ["43"] = new("43", "RS", "Rio Grande do Sul", "https://www.sefaz.rs.gov.br/NFCE/NFCE-COM.aspx"),
        ["11"] = new("11", "RO", "Rondônia", "https://www.nfce.sefin.ro.gov.br/"),
        ["14"] = new("14", "RR", "Roraima", "https://www.sefaz.rr.gov.br/nfce"),
        ["42"] = new("42", "SC", "Santa Catarina", "https://sat.sef.sc.gov.br/tax.NET/Sat.DFe.NFCe.Web/Consultas/ConsultaPublicaNFCe.aspx"),
        ["35"] = new("35", "SP", "São Paulo", "https://www.nfce.fazenda.sp.gov.br/NFCeConsultaPublica/Paginas/ConsultaPublica.aspx"),
        ["28"] = new("28", "SE", "Sergipe", "https://www.nfce.sefaz.se.gov.br/portal/portalNoticias.jsp"),
        ["17"] = new("17", "TO", "Tocantins", "https://www.sefaz.to.gov.br/nfce/consulta.jsf"),
    };

    private static readonly HashSet<string> KnownHosts = ByUfCode.Values
        .SelectMany(portal => new[] { portal.Host, $"www.{portal.Host}" })
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static bool TryResolveKey(string key, out NfePortal portal)
    {
        portal = null!;
        if (!IsValidAccessKey(key) || !ByUfCode.TryGetValue(key[..2], out var found)) return false;
        portal = found;
        return true;
    }

    public static bool IsValidAccessKey(string? key)
    {
        if (key is null || key.Length != 44 || key.Any(character => !char.IsAsciiDigit(character))) return false;
        var model = key.Substring(20, 2);
        if (model is not ("55" or "65") || !ByUfCode.ContainsKey(key[..2])) return false;

        var sum = 0;
        var weight = 2;
        for (var index = 42; index >= 0; index--)
        {
            sum += (key[index] - '0') * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }

        var remainder = sum % 11;
        var expectedDigit = remainder is 0 or 1 ? 0 : 11 - remainder;
        return key[43] - '0' == expectedDigit;
    }

    public static bool TryNormalizeAndValidateUrl(string? rawUrl, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 8192 || rawUrl.Any(char.IsControl)) return false;
        var candidate = rawUrl.Trim();
        if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            candidate = "https://" + candidate[7..];

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            parsed.Port != 443 ||
            !IsApprovedHost(parsed.IdnHost))
            return false;

        uri = parsed;
        return true;
    }

    public static bool IsApprovedHost(string host)
    {
        var normalized = host.TrimEnd('.');
        return KnownHosts.Contains(normalized) || normalized.EndsWith(".gov.br", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.None) || address.Equals(IPAddress.IPv6None) ||
            address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return false;

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var a = bytes[0];
            var b = bytes[1];
            return a != 0 && a != 10 && a != 127 && a < 224 &&
                   !(a == 100 && b is >= 64 and <= 127) &&
                   !(a == 169 && b == 254) &&
                   !(a == 172 && b is >= 16 and <= 31) &&
                   !(a == 192 && b == 168) &&
                   !(a == 198 && b is 18 or 19);
        }

        // Endereços globais IPv6 estão no prefixo 2000::/3.
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
               (bytes[0] & 0xE0) == 0x20;
    }
}
