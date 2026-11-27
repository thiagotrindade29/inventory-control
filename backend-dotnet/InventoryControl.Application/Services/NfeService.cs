using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using InventoryControl.Application.DTOs;

namespace InventoryControl.Application.Services;

public class NfeService
{
    private static readonly Regex ReceiptTotalRegex = new(
        @"(?:VALOR\s+A\s+PAGAR|VALOR\s+TOTAL\s+(?:A\s+PAGAR|DA\s+NOTA|DO\s+CUPOM|R\$)|TOTAL\s+(?:R\$|A\s+PAGAR|DA\s+(?:NOTA|COMPRA)|DO\s+CUPOM|PAGO))[^0-9]*([0-9][0-9.,]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public ParsedNfeDto ParseXml(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent))
        {
            throw new ArgumentException("O conteúdo XML não pode estar vazio.", nameof(xmlContent));
        }
        if (xmlContent.Length > 2_000_000)
            throw new ArgumentException("O arquivo XML ultrapassa o tamanho máximo permitido.", nameof(xmlContent));

        var doc = XDocument.Parse(xmlContent);
        XNamespace ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

        var result = new ParsedNfeDto();

        // 1. Extrair dados da tag <infNFe> (Chave de 44 dígitos)
        var infNfe = doc.Descendants(ns + "infNFe").FirstOrDefault()
                     ?? doc.Descendants("infNFe").FirstOrDefault();

        if (infNfe != null)
        {
            var idAttr = (string?)infNfe.Attribute("Id");
            if (!string.IsNullOrEmpty(idAttr))
            {
                // Formato padrão: NFe3524... (remove o prefixo 'NFe')
                result.NfeKey = Regex.Replace(idAttr, @"^NFe", "");
            }
        }

        // 2. Extrair dados do Emitente (Nome do Mercado e CNPJ)
        var emit = doc.Descendants(ns + "emit").FirstOrDefault()
                   ?? doc.Descendants("emit").FirstOrDefault();

        if (emit != null)
        {
            result.StoreName = (string?)emit.Element(ns + "xFant") ?? (string?)emit.Element("xFant")
                ?? (string?)emit.Element(ns + "xNome") ?? (string?)emit.Element("xNome") ?? "Supermercado";
            result.Cnpj = (string?)emit.Element(ns + "CNPJ") ?? (string?)emit.Element("CNPJ");
        }
        else
        {
            result.StoreName = "Supermercado";
        }

        // 3. Extrair Data de Emissão (<dhEmi> ou <dEmi>)
        var ide = doc.Descendants(ns + "ide").FirstOrDefault()
                  ?? doc.Descendants("ide").FirstOrDefault();

        if (ide != null)
        {
            result.InvoiceNumber = (string?)ide.Element(ns + "nNF") ?? (string?)ide.Element("nNF");
            var dhEmi = (string?)ide.Element(ns + "dhEmi") ?? (string?)ide.Element("dhEmi")
                        ?? (string?)ide.Element(ns + "dEmi") ?? (string?)ide.Element("dEmi");

            if (!string.IsNullOrEmpty(dhEmi) && DateTime.TryParse(dhEmi, out var parsedDate))
            {
                result.IssueDate = parsedDate.ToUniversalTime();
            }
        }
        result.IssueDate ??= DateTime.UtcNow;

        // 4. Extrair Total da Nota (<vNF>)
        var totalElem = doc.Descendants(ns + "vNF").FirstOrDefault()
                        ?? doc.Descendants("vNF").FirstOrDefault();

        if (totalElem != null && decimal.TryParse((string)totalElem, NumberStyles.Any, CultureInfo.InvariantCulture, out var total))
        {
            result.TotalAmount = total;
        }

        // 5. Extrair Itens da Nota (<det><prod>)
        var detElements = doc.Descendants(ns + "det")
                             .Concat(doc.Descendants("det"))
                             .Distinct();

        foreach (var det in detElements)
        {
            var prod = det.Element(ns + "prod") ?? det.Element("prod");
            if (prod == null) continue;

            var desc = (string?)prod.Element(ns + "xProd") ?? (string?)prod.Element("xProd") ?? "Item";
            var barcode = (string?)prod.Element(ns + "cEAN") ?? (string?)prod.Element("cEAN");
            if (barcode == "SEM GTIN" || barcode == "sem gtin") barcode = null;

            var unit = (string?)prod.Element(ns + "uCom") ?? (string?)prod.Element("uCom") ?? "UN";

            var qComStr = (string?)prod.Element(ns + "qCom") ?? (string?)prod.Element("qCom") ?? "1";
            var vUnComStr = (string?)prod.Element(ns + "vUnCom") ?? (string?)prod.Element("vUnCom") ?? "0";
            var vProdStr = (string?)prod.Element(ns + "vProd") ?? (string?)prod.Element("vProd") ?? "0";

            decimal.TryParse(qComStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var quantity);
            decimal.TryParse(vUnComStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var unitPrice);
            decimal.TryParse(vProdStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var totalPrice);

            if (totalPrice == 0 && quantity > 0 && unitPrice > 0)
            {
                totalPrice = Math.Round(quantity * unitPrice, 2);
            }

            var item = new ParsedNfeItemDto
            {
                Index = result.Items.Count + 1,
                Description = desc.Trim(),
                Code = (string?)prod.Element(ns + "cProd") ?? (string?)prod.Element("cProd"),
                Barcode = barcode?.Trim(),
                Quantity = quantity,
                UnitPrice = unitPrice,
                TotalPrice = totalPrice,
                Unit = unit.Trim(),
                SuggestedCategory = GuessCategory(desc)
            };

            result.Items.Add(item);
        }

        if (result.TotalAmount == 0 && result.Items.Count > 0)
        {
            result.TotalAmount = result.Items.Sum(i => i.TotalPrice);
            result.TotalAmountIsEstimated = result.TotalAmount > 0;
        }

        result.TotalItems = result.Items.Count;

        return result;
    }

    public ParsedNfeDto ParseSefazHtml(string html)
    {
        const string keyPattern = @"(?<!\d)\d{44}(?!\d)";
        var document = new HtmlParser().ParseDocument(html);
        var result = new ParsedNfeDto
        {
            Source = "SEFAZ_URL",
            StoreName = FindStoreName(document) ?? "Supermercado",
            NfeKey = Regex.Match(html, keyPattern).Value is { Length: 44 } key ? key : null
        };

        var cnpjMatch = Regex.Match(document.Body?.TextContent ?? string.Empty, @"CNPJ\s*:?\s*([\d.\-/]+)", RegexOptions.IgnoreCase);
        if (cnpjMatch.Success)
            result.Cnpj = cnpjMatch.Groups[1].Value.Trim();

        result.TotalAmount = ParseExplicitInvoiceTotal(document);

        // Modelo de página SEFAZ mais comum (#tabResult / tr#ItemNNN).
        var sefazRows = document.QuerySelectorAll("#tabResult tr, tr[id^='Item']");
        foreach (var row in sefazRows)
        {
            var name = NormalizeWhitespace(row.QuerySelector(".txtTit")?.TextContent);
            if (string.IsNullOrWhiteSpace(name)) continue;

            var rowText = NormalizeWhitespace(row.TextContent);
            var code = Regex.Match(rowText, @"C[oó]digo\s*:\s*([^\s)]+)", RegexOptions.IgnoreCase).Groups[1].Value;
            var quantityMatch = Regex.Match(rowText, @"Qtde\.?\s*:?\s*([0-9.,]+)", RegexOptions.IgnoreCase);
            var unitMatch = Regex.Match(rowText, @"\b(?:UN|Unid|Unidade)\.?\s*:?\s*([A-Za-zÀ-ÿ]{1,6})", RegexOptions.IgnoreCase);
            var priceMatch = Regex.Match(rowText, @"Vl\.?\s*Unit\.?\s*:?\s*(?:R\$\s*)?([0-9.,]+)", RegexOptions.IgnoreCase);
            var totalText = FirstText(row, ".valor", ".Rtotal", "[class*='totalItem']");
            var quantity = quantityMatch.Success ? ParseBrazilianDecimal(quantityMatch.Groups[1].Value) : 1m;
            var unitPrice = priceMatch.Success ? ParseBrazilianDecimal(priceMatch.Groups[1].Value) : 0m;
            var totalPrice = ParseBrazilianDecimal(totalText ?? string.Empty);
            if (totalPrice <= 0 && quantity > 0 && unitPrice > 0)
                totalPrice = Math.Round(quantity * unitPrice, 2);

            result.Items.Add(new ParsedNfeItemDto
            {
                Index = result.Items.Count + 1,
                Description = name,
                Code = string.IsNullOrWhiteSpace(code) ? null : code,
                Barcode = code.Length >= 8 ? code : null,
                Quantity = quantity > 0 ? quantity : 1m,
                UnitPrice = unitPrice,
                TotalPrice = totalPrice,
                Unit = NormalizeUnit(unitMatch.Groups[1].Value),
                SuggestedCategory = GuessCategory(name)
            });
        }

        // Alguns estados publicam tabelas com títulos/colunas diferentes. Em vez
        // de depender do HTML exato, localiza a tabela pelos cabeçalhos semânticos.
        if (result.Items.Count == 0)
            ParseSemanticTables(document, result);

        if (result.TotalAmount <= 0 && result.Items.Count > 0)
        {
            result.TotalAmount = Math.Round(result.Items.Sum(item => item.TotalPrice), 2);
            result.TotalAmountIsEstimated = result.TotalAmount > 0;
        }

        result.TotalAmount = Math.Round(result.TotalAmount, 2);
        result.TotalItems = result.Items.Count;
        return result;
    }

    private static string? FindStoreName(IDocument document)
    {
        foreach (var element in document.QuerySelectorAll("#u20, .txtTopo, [id*='Razao'], [id*='Emitente'], [id*='NomeEmitente'], .nomeFantasia, h1, h2"))
        {
            var text = NormalizeWhitespace(element.TextContent);
            if (text.Length >= 3 && !Regex.IsMatch(text, @"documento auxiliar|danfe|consulta p[uú]blica|^nfc-e|^nf-e", RegexOptions.IgnoreCase))
                return text;
        }
        return null;
    }

    private static decimal ParseExplicitInvoiceTotal(IDocument document)
    {
        var totalElement = document.QuerySelector("#totalNota, #totalNfce, [id*='totalNota'], [class*='totalNota'], [id*='totalNfce']");
        if (totalElement is not null)
        {
            var parsed = ParseBrazilianDecimal(totalElement.TextContent);
            if (parsed > 0) return parsed;
        }

        var bodyText = NormalizeWhitespace(document.Body?.TextContent);
        var explicitLabel = Regex.Match(bodyText,
            @"(?:VALOR\s+A\s+PAGAR|VALOR\s+TOTAL\s+A\s+PAGAR|VALOR\s+TOTAL\s+DA\s+NOTA|TOTAL\s+DA\s+NOTA|TOTAL\s+DO\s+CUPOM|TOTAL\s+DA\s+COMPRA)\s*:?[\sR$]*([0-9][0-9.]*,[0-9]{2})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return explicitLabel.Success ? ParseBrazilianDecimal(explicitLabel.Groups[1].Value) : 0m;
    }

    private void ParseSemanticTables(IDocument document, ParsedNfeDto result)
    {
        foreach (var table in document.QuerySelectorAll("table"))
        {
            var header = table.QuerySelector("thead tr") ?? table.QuerySelector("tr");
            if (header is null) continue;
            var headings = header.QuerySelectorAll("th, td").Select(cell => NormalizeWhitespace(cell.TextContent).ToLowerInvariant()).ToArray();
            if (headings.Length < 3 || !headings.Any(text => text.Contains("descri") || text.Contains("produto") || text.Contains("mercadoria")))
                continue;

            IEnumerable<IElement> rows = table.QuerySelectorAll("tbody tr");
            if (!rows.Any()) rows = table.QuerySelectorAll("tr").Skip(1);
            var descriptionIndex = FindHeading(headings, "descri", "produto", "mercadoria");
            var codeIndex = FindHeading(headings, "cód", "cod", "ean");
            var quantityIndex = FindHeading(headings, "qtd", "quant");
            var unitIndex = FindHeading(headings, "unid", "un.", "unidade");
            var unitPriceIndex = FindHeading(headings, "unit", "vl. un", "valor un");
            var itemTotalIndex = FindHeading(headings, "total");

            foreach (var row in rows)
            {
                var cells = row.QuerySelectorAll("th, td").Select(cell => NormalizeWhitespace(cell.TextContent)).ToArray();
                if (cells.Length < 3) continue;
                var description = CellAt(cells, descriptionIndex);
                if (string.IsNullOrWhiteSpace(description))
                    description = cells.FirstOrDefault(value => value.Length >= 3 && value.Any(char.IsLetter));
                if (string.IsNullOrWhiteSpace(description) || Regex.IsMatch(description, @"^(?:sub)?total\b", RegexOptions.IgnoreCase)) continue;

                var code = CellAt(cells, codeIndex);
                var quantity = ParseBrazilianDecimal(CellAt(cells, quantityIndex));
                var unitPrice = ParseBrazilianDecimal(CellAt(cells, unitPriceIndex));
                var totalPrice = ParseBrazilianDecimal(CellAt(cells, itemTotalIndex));
                var effectiveQuantity = quantity > 0 ? quantity : 1m;
                if (unitPrice <= 0 && totalPrice > 0) unitPrice = Math.Round(totalPrice / effectiveQuantity, 4);
                if (totalPrice <= 0 && unitPrice > 0) totalPrice = Math.Round(unitPrice * effectiveQuantity, 2);

                result.Items.Add(new ParsedNfeItemDto
                {
                    Index = result.Items.Count + 1,
                    Description = description,
                    Code = string.IsNullOrWhiteSpace(code) ? null : code,
                    Barcode = code.Length >= 8 ? code : null,
                    Quantity = quantity > 0 ? quantity : 1m,
                    UnitPrice = unitPrice,
                    TotalPrice = totalPrice,
                    Unit = NormalizeUnit(CellAt(cells, unitIndex)),
                    SuggestedCategory = GuessCategory(description)
                });
            }

            if (result.Items.Count > 0) return;
        }
    }

    private static int FindHeading(string[] headings, params string[] candidates) =>
        Array.FindIndex(headings, heading => candidates.Any(candidate => heading.Contains(candidate, StringComparison.OrdinalIgnoreCase)));

    private static string CellAt(string[] cells, int index) => index >= 0 && index < cells.Length ? cells[index] : string.Empty;

    private static string? FirstText(IElement element, params string[] selectors) =>
        selectors.Select(selector => element.QuerySelector(selector)?.TextContent)
            .Select(NormalizeWhitespace)
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    private static string NormalizeWhitespace(string? value) => Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();

    private static string NormalizeUnit(string? unit) =>
        string.Equals(unit?.Trim(), "kg", StringComparison.OrdinalIgnoreCase) ? "kg" : "un";

    public ParsedNfeDto ParseReceiptText(string text)
    {
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();

        var result = new ParsedNfeDto
        {
            Source = "TEXT_OCR",
            StoreName = lines.Take(5).FirstOrDefault(line =>
                line.Length >= 3 && !Regex.IsMatch(line, @"CNPJ|CUPOM|EXTRATO|NOTA FISCAL|DANFE", RegexOptions.IgnoreCase))
                ?? "Mercado / Estabelecimento"
        };

        string? pendingName = null;
        string? pendingBarcode = null;

        foreach (var line in lines)
        {
            var upper = line.ToUpperInvariant();
            // Linhas de contagem como "Qtd. total de itens: 12" não são valores monetários.
            if (upper.Contains("TOTAL") && Regex.IsMatch(upper, @"\b(?:ITENS?|UNIDADES?|QUANTIDADE|QTD)\b"))
            {
                continue;
            }

            var receiptTotal = ReceiptTotalRegex.Match(upper);
            if (receiptTotal.Success)
            {
                result.TotalAmount = ParseBrazilianDecimal(receiptTotal.Groups[1].Value);
                continue;
            }

            if (Regex.IsMatch(upper,
                @"EXTRATO|CNPJ|TRIBUTOS|VALOR APROX|FORMA DE PAGAMENTO|DINHEIRO|CART[AÃ]O|TROCO|CHAVE DE ACESSO|CONSULTA PELA CHAVE|PROTOCOLO",
                RegexOptions.IgnoreCase))
                continue;

            var match = Regex.Match(line,
                @"^(?:(\d+)\s+)?(?:(\d{8,14})\s+)?(.+?)\s+([0-9\.,]+)\s*(KG|UN|PC|CX|LT|G|ML)?\s*[xX*]\s*([0-9\.,]+)\s*(?:[=\s]+)?([0-9\.,]+)?$",
                RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var name = Regex.Replace(match.Groups[3].Value.Trim(), @"^\d+\s+", "");
                var quantity = ParseBrazilianDecimal(match.Groups[4].Value);
                if (quantity <= 0) quantity = 1m;
                var unitPrice = ParseBrazilianDecimal(match.Groups[6].Value);
                var total = match.Groups[7].Success
                    ? ParseBrazilianDecimal(match.Groups[7].Value)
                    : quantity * unitPrice;
                var barcode = match.Groups[2].Success ? match.Groups[2].Value : null;

                result.Items.Add(new ParsedNfeItemDto
                {
                    Index = result.Items.Count + 1,
                    Description = name,
                    Code = barcode,
                    Barcode = barcode,
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                    TotalPrice = total,
                    Unit = string.Equals(match.Groups[5].Value, "kg", StringComparison.OrdinalIgnoreCase) ? "kg" : "un",
                    SuggestedCategory = GuessCategory(name)
                });
                pendingName = null;
                pendingBarcode = null;
                continue;
            }

            var calculation = Regex.Match(line,
                @"^([0-9\.,]+)\s*(KG|UN|PC|CX|LT|G|ML)?\s*[xX*]\s*([0-9\.,]+)\s*(?:[=\s]+)?([0-9\.,]+)?$",
                RegexOptions.IgnoreCase);
            if (calculation.Success && pendingName != null)
            {
                var quantity = ParseBrazilianDecimal(calculation.Groups[1].Value);
                if (quantity <= 0) quantity = 1m;
                var unitPrice = ParseBrazilianDecimal(calculation.Groups[3].Value);
                var total = calculation.Groups[4].Success
                    ? ParseBrazilianDecimal(calculation.Groups[4].Value)
                    : quantity * unitPrice;
                result.Items.Add(new ParsedNfeItemDto
                {
                    Index = result.Items.Count + 1,
                    Description = pendingName,
                    Code = pendingBarcode,
                    Barcode = pendingBarcode,
                    Quantity = quantity,
                    UnitPrice = unitPrice,
                    TotalPrice = total,
                    Unit = string.Equals(calculation.Groups[2].Value, "kg", StringComparison.OrdinalIgnoreCase) ? "kg" : "un",
                    SuggestedCategory = GuessCategory(pendingName)
                });
                pendingName = null;
                pendingBarcode = null;
                continue;
            }

            var nameLine = Regex.Match(line,
                @"^(?:(?:\d{1,4})\s+)?(?:(\d{8,14})\s+)?([A-Za-zÀ-ÿ0-9\s.\-/%]+)$");
            if (nameLine.Success && nameLine.Groups[2].Value.Trim().Length >= 3)
            {
                pendingBarcode = nameLine.Groups[1].Success ? nameLine.Groups[1].Value : null;
                pendingName = nameLine.Groups[2].Value.Trim();
            }
        }

        if (result.TotalAmount <= 0 && result.Items.Count > 0)
        {
            result.TotalAmount = result.Items.Sum(i => i.TotalPrice);
            result.TotalAmountIsEstimated = result.TotalAmount > 0;
        }

        result.TotalAmount = Math.Round(result.TotalAmount, 2);
        result.TotalItems = result.Items.Count;
        return result;
    }

    private static string? ExtractClassText(string html, string className)
    {
        var pattern = $"<(?:span|td)[^>]*class=[\\\"'][^\\\"']*{Regex.Escape(className)}[^\\\"']*[\\\"'][^>]*>(.*?)</(?:span|td)>";
        var match = Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return match.Success ? CleanHtml(match.Groups[1].Value) : null;
    }

    private static string CleanHtml(string value) =>
        WebUtility.HtmlDecode(Regex.Replace(value, "<[^>]+>", " ")).Trim();

    private static decimal ParseBrazilianDecimal(string value)
    {
        var normalized = Regex.Replace(value, @"[^0-9,.-]", "").Trim();
        if (normalized.Contains(','))
            normalized = normalized.Replace(".", "").Replace(',', '.');

        return decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0m;
    }

    // Heurística de classificação inteligente por palavra-chave
    public string GuessCategory(string description)
    {
        var text = description.ToLowerInvariant();

        if (Regex.IsMatch(text, @"(sab[aã]o|amaciante|detergente|desinfetante|cloro|alvejante|esponja|multiuso|limpador|lustra|vassoura|rodo|papel toalha|saco lixo)"))
            return "Limpeza";

        if (Regex.IsMatch(text, @"(shampoo|condicionador|sabonete|creme dental|escova|desodorante|fio dental|absorvente|papel higi[eê]nico|hidratante|barbear)"))
            return "Higiene";

        if (Regex.IsMatch(text, @"(carne|bife|acem|alcatra|frango|peito|coxa|costela|lingui[cç]a|bacon|salsicha|peixe|tilapia|salmao)"))
            return "Açougue & Carnes";

        if (Regex.IsMatch(text, @"(p[aã]o|torrada|biscoito|bolacha|bolo|mussarela|presunto|queijo|requeij[aã]o|manteiga|margarina|iogurte|leite)"))
            return "Padaria & Laticínios";

        if (Regex.IsMatch(text, @"(arroz|feij[aã]o|macarr[aã]o|azeite|[oó]leo|farinha|a[cç][uú]car|caf[eé]|sal|molho|milho|ervilha|atum|sardinha)"))
            return "Despensa";

        if (Regex.IsMatch(text, @"(ma[cç][aã]|banana|tomate|cebola|alho|batata|cenoura|alface|laranja|lim[aã]o|melancia|uva)"))
            return "Hortifruti";

        if (Regex.IsMatch(text, @"(refrigerante|suco|cerveja|vinho|ch[aá]|água|bebida)"))
            return "Bebidas";

        return "Geral";
    }
}

