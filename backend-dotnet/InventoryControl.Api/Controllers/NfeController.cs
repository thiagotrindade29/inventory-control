using InventoryControl.Application.DTOs;
using InventoryControl.Application.Services;
using InventoryControl.Domain.Entities;
using InventoryControl.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.RegularExpressions;

namespace InventoryControl.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class NfeController : ControllerBase
{
    private const int MaxSefazResponseBytes = 4 * 1024 * 1024;
    private const int MaxSefazRedirects = 4;
    private readonly NfeService _nfeService;
    private readonly AppDbContext _context;
    private readonly ILogger<NfeController> _logger;
    private readonly IHttpClientFactory _httpClientFactory;

    public NfeController(
        NfeService nfeService,
        AppDbContext context,
        ILogger<NfeController> logger,
        IHttpClientFactory httpClientFactory)
    {
        _nfeService = nfeService;
        _context = context;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
    }

    // POST: api/nfe/parse-xml
    [HttpPost("parse-xml")]
    public async Task<ActionResult<ParsedNfeDto>> ParseXml([FromBody] ParseXmlRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.XmlContent))
        {
            return BadRequest(new { error = "O conteúdo XML é obrigatório." });
        }

        try
        {
            var parsed = _nfeService.ParseXml(dto.XmlContent);
            await MatchProductsWithDatabase(parsed);
            return Ok(parsed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao processar o XML da NF-e.");
            return BadRequest(new { error = "Erro ao processar o arquivo XML da NF-e.", details = ex.Message });
        }
    }

    // POST: api/nfe/upload-xml
    [HttpPost("upload-xml")]
    public async Task<ActionResult<ParsedNfeDto>> UploadXml(IFormFile file)
    {
        if (file == null || file.Length == 0)
        {
            return BadRequest(new { error = "Selecione um arquivo XML válido." });
        }

        try
        {
            using var reader = new StreamReader(file.OpenReadStream());
            var xmlContent = await reader.ReadToEndAsync();

            var parsed = _nfeService.ParseXml(xmlContent);
            await MatchProductsWithDatabase(parsed);
            return Ok(parsed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao processar o upload do XML.");
            return BadRequest(new { error = "Falha ao ler o arquivo XML enviado.", details = ex.Message });
        }
    }

    [HttpPost("parse-url")]
    public async Task<ActionResult<ParsedNfeDto>> ParseUrl(
        [FromBody] ParseUrlRequestDto dto,
        CancellationToken cancellationToken)
    {
        if (!NfePortalCatalog.TryNormalizeAndValidateUrl(dto.Url, out var uri))
            return BadRequest(new { error = "Esse link não pertence a um portal de nota fiscal autorizado. Leia o QR Code oficial do cupom." });

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            var client = _httpClientFactory.CreateClient("NfeSefaz");
            var currentUri = uri;

            for (var redirect = 0; redirect <= MaxSefazRedirects; redirect++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Headers.UserAgent.ParseAdd(
                    "Mozilla/5.0 (compatible; AstroGestao/1.0; +https://astrogestao.app)");
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml,text/xml;q=0.9");
                request.Headers.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9");

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    if (redirect == MaxSefazRedirects || response.Headers.Location is null)
                        return BadGateway("O portal da SEFAZ redirecionou a consulta muitas vezes.");

                    var redirectUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);
                    if (!NfePortalCatalog.TryNormalizeAndValidateUrl(redirectUri.ToString(), out currentUri))
                        return BadRequest(new { error = "O portal tentou abrir um endereço externo não autorizado. A consulta foi interrompida." });
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                    return BadGateway("O portal da SEFAZ está indisponível ou recusou a consulta.");

                var mediaType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (mediaType is not ("text/html" or "application/xhtml+xml" or "application/xml" or "text/xml"))
                    return UnprocessableEntity(new { error = "O portal não retornou uma página de nota fiscal compatível." });

                string page;
                try
                {
                    page = await ReadLimitedResponseAsync(response, timeout.Token);
                }
                catch (InvalidDataException)
                {
                    return StatusCode(StatusCodes.Status413PayloadTooLarge,
                        new { error = "A resposta do portal é grande demais para processar com segurança." });
                }

                ParsedNfeDto parsed;
                if ((mediaType is "application/xml" or "text/xml") && page.Contains("<infNFe", StringComparison.OrdinalIgnoreCase))
                    parsed = _nfeService.ParseXml(page);
                else
                    parsed = _nfeService.ParseSefazHtml(page);

                parsed.Url = currentUri.ToString();
                parsed.PortalUrl = currentUri.ToString();
                parsed.NfeKey ??= Regex.Match(currentUri.ToString(), @"(?<!\d)\d{44}(?!\d)").Value is { Length: 44 } key ? key : null;

                if (parsed.Items.Count == 0)
                {
                    parsed.RequiresUserAction = true;
                    parsed.UserMessage = PageRequiresHumanConfirmation(page)
                        ? "A SEFAZ pediu uma confirmação na página oficial. Abra o portal pelo botão abaixo e conclua a verificação; depois importe o XML ou uma foto nítida do cupom."
                        : "O portal abriu, mas não disponibilizou a lista de produtos para leitura automática. Você pode abrir a consulta oficial ou importar o XML/foto do cupom.";
                    return Ok(parsed);
                }

                await MatchProductsWithDatabase(parsed);
                return Ok(parsed);
            }

            return BadGateway("Não foi possível concluir a consulta à SEFAZ.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout,
                new { error = "Tempo limite esgotado ao consultar a SEFAZ. O portal estadual pode estar instável." });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Falha ao consultar a URL da SEFAZ.");
            return BadGateway("Não foi possível conectar ao portal oficial da SEFAZ.");
        }
    }

    [HttpPost("parse-key")]
    public ActionResult<ParsedNfeDto> ParseAccessKey([FromBody] ParseKeyRequestDto dto)
    {
        var key = Regex.Replace(dto.AccessKey ?? string.Empty, @"\D", string.Empty);
        if (key.Length != 44)
            return BadRequest(new { error = "A chave precisa conter exatamente 44 números." });
        if (!NfePortalCatalog.IsValidAccessKey(key))
            return BadRequest(new { error = "A chave informada não passou na validação. Confira os números no cupom." });
        if (key.Substring(20, 2) != "65")
            return BadRequest(new { error = "Essa chave é de uma NF-e modelo 55. Para importar os produtos, selecione o XML da nota; a consulta pública pelo app é para NFC-e modelo 65." });
        if (!NfePortalCatalog.TryResolveKey(key, out var portal))
            return BadRequest(new { error = "Não identificamos o estado emissor dessa nota." });

        return Ok(new ParsedNfeDto
        {
            Source = "SEFAZ_KEY",
            NfeKey = key,
            PortalUrl = portal.ConsultationUrl,
            RequiresUserAction = true,
            UserMessage = $"A chave é válida e pertence a {portal.Name}. Esse portal pode pedir confirmação humana. Abra a consulta oficial; para trazer os produtos para cá, use o QR Code, o XML ou uma foto nítida do cupom."
        });
    }

    private ObjectResult BadGateway(string message) =>
        StatusCode(StatusCodes.Status502BadGateway, new { error = message });

    private static bool PageRequiresHumanConfirmation(string page) =>
        Regex.IsMatch(page, @"captcha|recaptcha|hcaptcha|não sou um robô|nao sou um robo|verifica[cç][aã]o de seguran[cç]a",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static async Task<string> ReadLimitedResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (destination.Length + read > MaxSefazResponseBytes)
                throw new InvalidDataException("SEFAZ response exceeded the processing limit.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
        return Encoding.UTF8.GetString(destination.ToArray());
    }

    [HttpPost("parse-text")]
    public async Task<ActionResult<ParsedNfeDto>> ParseText([FromBody] ParseTextRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Text))
            return BadRequest(new { error = "Texto do cupom não informado." });

        var parsed = _nfeService.ParseReceiptText(dto.Text);
        if (parsed.Items.Count == 0)
            return UnprocessableEntity(new
            {
                error = "Nenhum item com quantidade e preço foi identificado no texto. Confira o texto ou digite os itens."
            });

        await MatchProductsWithDatabase(parsed);
        return Ok(parsed);
    }

    private async Task MatchProductsWithDatabase(ParsedNfeDto nfe)
    {
        var existingProducts = await _context.Products.Include(p => p.Category).ToListAsync();
        var categories = await _context.Categories.OrderBy(c => c.Name).ToListAsync();
        var productsById = existingProducts.ToDictionary(product => product.Id);
        var marketKey = NormalizeProductKey(nfe.StoreName);
        var marketIdentifiers = await _context.ProductIdentifiers
            .Where(identifier => identifier.MarketName == marketKey)
            .ToDictionaryAsync(identifier => identifier.Code);

        foreach (var item in nfe.Items)
        {
            Product? matched = null;
            var itemCodes = new[] { item.Code?.Trim(), item.Barcode?.Trim() }
                .Where(code => !string.IsNullOrWhiteSpace(code))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var code in itemCodes)
            {
                if (marketIdentifiers.TryGetValue(code!, out var identifier) &&
                    productsById.TryGetValue(identifier.ProductId, out matched))
                    break;
            }

            if (matched is null && !string.IsNullOrWhiteSpace(item.Barcode) && item.Barcode.Length >= 8)
                matched = existingProducts.FirstOrDefault(product =>
                    product.Barcode == item.Barcode || product.Sku == item.Barcode);

            if (matched is null)
            {
                var normalizedDescription = NormalizeProductKey(item.Description);
                var exactMatches = existingProducts
                    .Where(product => NormalizeProductKey(product.Name) == normalizedDescription)
                    .Take(2)
                    .ToList();
                if (exactMatches.Count == 1)
                    matched = exactMatches[0];
            }

            var category = matched?.Category ?? categories.FirstOrDefault(c =>
                string.Equals(c.Name, item.SuggestedCategory, StringComparison.OrdinalIgnoreCase))
                ?? categories.FirstOrDefault(c =>
                    string.Equals(c.Name, "Alimentos & Despensa", StringComparison.OrdinalIgnoreCase))
                ?? categories.FirstOrDefault();

            item.Index = nfe.Items.IndexOf(item) + 1;
            item.ProductId = matched?.Id;
            item.IsExisting = matched != null;
            item.CurrentStock = matched?.Quantity ?? 0;
            item.PreviousUnitPrice = matched?.UnitPrice ?? item.UnitPrice;
            item.CategoryId = category?.Id;
            item.CategoryName = category?.Name ?? item.SuggestedCategory;
            item.CategoryColor = category?.Color ?? "#3b82f6";
            item.Location = matched?.Location ?? "Despensa";

        }
    }

    private static string NormalizeProductKey(string value)
    {
        var decomposed = (value ?? string.Empty).Trim().Normalize(System.Text.NormalizationForm.FormD);
        var withoutDiacritics = new string(decomposed
            .Where(character => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(character) !=
                                System.Globalization.UnicodeCategory.NonSpacingMark)
            .ToArray());
        return System.Text.RegularExpressions.Regex.Replace(withoutDiacritics, @"\s+", " ")
            .Trim()
            .ToUpperInvariant();
    }
}
