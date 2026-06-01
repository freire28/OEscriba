using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using MCOEWeb.Services;

namespace MCOEWeb.Pages;

public class PedidosModel : PageModel
{
    private static readonly List<string> UfsBrasil = new()
    {
        "AC", "AL", "AP", "AM", "BA", "CE", "DF", "ES", "GO", "MA",
        "MT", "MS", "MG", "PA", "PB", "PR", "PE", "PI", "RJ", "RN",
        "RS", "RO", "RR", "SC", "SP", "SE", "TO"
    };

    private readonly PedidosConsolidadoService _pedidos;
    private readonly IMemoryCache _cache;

    private static readonly TimeSpan PedidosLinhasCacheTtl = TimeSpan.FromMinutes(15);

    /// <summary>Máximo de dias no intervalo (inclusive) quando data inicial e final estão preenchidas.</summary>
    private const int MaxDiasIntervaloFiltroPedidos = 31;

    public PedidosModel(PedidosConsolidadoService pedidos, IMemoryCache cache)
    {
        _pedidos = pedidos;
        _cache = cache;
    }

    [BindProperty(SupportsGet = true)]
    public string? Buscar { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTime? Di { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTime? Df { get; set; }
    public string? DiIso => Di?.ToString("yyyy-MM-dd");
    public string? DfIso => Df?.ToString("yyyy-MM-dd");

    [BindProperty(SupportsGet = true)]
    public string? Uf { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Cliente { get; set; }

    /// <summary>Filtro por <c>numero_ecommerce</c> do pedido (contém o texto informado).</summary>
    [BindProperty(SupportsGet = true)]
    public string? NumeroEcommerce { get; set; }

    [BindProperty(SupportsGet = true)]
    public bool McNegativa { get; set; }

    [BindProperty(SupportsGet = true)]
    public int P { get; set; } = 1;

    /// <summary>g = grid, c = cards, graf = gráfico UF</summary>
    [BindProperty(SupportsGet = true)]
    public string V { get; set; } = "g";

    /// <summary>Coluna de ordenação da grid (ex.: ecom, dt, vv). Vazio = ordem padrão do serviço.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Ord { get; set; }

    [BindProperty(SupportsGet = true)]
    public bool Desc { get; set; }

    public List<LinhaConsolidadoMc> Linhas { get; private set; } = new();
    public int TotalRegistros { get; private set; }
    /// <summary>Totais do filtro atual (todos os registros, não só a página).</summary>
    public decimal TotalValorVenda { get; private set; }
    public decimal TotalMc { get; private set; }
    public decimal? TotalMcPercent => PedidosViewFormat.McPercent(TotalMc, TotalValorVenda);
    public List<UfResumoPedidos> UfsResumo { get; private set; } = new();
    public int MaiorQtdUf => UfsResumo.Count == 0 ? 0 : UfsResumo.Max(x => x.Quantidade);
    public List<string> UfsDisponiveis { get; private set; } = new();
    public string? Erro { get; private set; }
    public bool ModoCards => string.Equals(V, "c", StringComparison.OrdinalIgnoreCase);

    public bool ModoGrafico => string.Equals(V, "graf", StringComparison.OrdinalIgnoreCase);

    public int TotalPaginas => TotalRegistros <= 0
        ? 1
        : (TotalRegistros + PedidosConsolidadoService.TamanhoPagina - 1) / PedidosConsolidadoService.TamanhoPagina;

    public int PaginaEfetiva { get; private set; } = 1;

    public int PrimeiroItemPagina => TotalRegistros == 0 ? 0 : (PaginaEfetiva - 1) * PedidosConsolidadoService.TamanhoPagina + 1;

    public int UltimoItemPagina => TotalRegistros == 0
        ? 0
        : Math.Min(PaginaEfetiva * PedidosConsolidadoService.TamanhoPagina, TotalRegistros);

    /// <summary>Registros da página atual em JSON para preencher o modal de detalhe no cliente.</summary>
    public string LinhasModalJson =>
        Linhas.Count == 0
            ? "[]"
            : JsonSerializer.Serialize(
                Linhas.Select(l => new
                {
                    id = l.Dados.IdConsolidacao,
                    idNota = l.Dados.IdNota,
                    numeroEcommerce = l.NumeroEcommerce,
                    dataPedido = l.DataPedido,
                    cliente = l.Dados.Cliente,
                    ufVenda = l.Dados.UfVenda,
                    valorVenda = l.Dados.ValorVenda,
                    taxaMarketplace = l.Dados.TaxaMarketplace,
                    valorFrete = l.Dados.ValorFrete,
                    icms = l.Dados.Icms,
                    pis = l.Dados.Pis,
                    cofins = l.Dados.Cofins,
                    difal = l.Dados.Difal,
                    precoCustoTotal = l.PrecoCustoTotal,
                    mc = l.Mc,
                    mcPercent = PedidosViewFormat.McPercent(l.Mc, l.Dados.ValorVenda)
                }).ToList());

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        UfsDisponiveis = UfsBrasil;
        Uf = string.IsNullOrWhiteSpace(Uf) ? null : Uf.Trim().ToUpperInvariant();
        NumeroEcommerce = string.IsNullOrWhiteSpace(NumeroEcommerce) ? null : NumeroEcommerce.Trim();

        if (Buscar != "1")
            return;

        if (!ValidarIntervaloDatasPedido(out var msgDatas))
        {
            Erro = msgDatas;
            Linhas = new List<LinhaConsolidadoMc>();
            TotalRegistros = 0;
            TotalValorVenda = 0m;
            TotalMc = 0m;
            UfsResumo = new();
            return;
        }

        var filtro = new PedidosListagemFiltro(Di, Df, Uf ?? "", Cliente ?? "", NumeroEcommerce);
        try
        {
            var todas = await ObterLinhasDoCacheOuBancoAsync(filtro, cancellationToken);
            todas = AplicarOrdenacaoExibicao(todas);
            TotalRegistros = todas.Count;
            TotalValorVenda = todas.Sum(l => l.Dados.ValorVenda ?? 0m);
            TotalMc = todas.Sum(l => l.Mc ?? 0m);
            UfsResumo = todas
                .GroupBy(l => (l.Dados.UfVenda ?? "").Trim().ToUpperInvariant())
                .Where(g => g.Key.Length == 2)
                .Select(g => new UfResumoPedidos(
                    g.Key,
                    g.Count(),
                    g.Sum(x => x.Dados.ValorVenda ?? 0m)))
                .OrderByDescending(x => x.Quantidade)
                .ThenBy(x => x.Uf)
                .ToList();

            var totalPaginas = TotalRegistros <= 0
                ? 1
                : (TotalRegistros + PedidosConsolidadoService.TamanhoPagina - 1) / PedidosConsolidadoService.TamanhoPagina;
            PaginaEfetiva = Math.Clamp(P, 1, totalPaginas);
            if (P != PaginaEfetiva)
                P = PaginaEfetiva;

            var skip = (PaginaEfetiva - 1) * PedidosConsolidadoService.TamanhoPagina;
            Linhas = todas.Skip(skip).Take(PedidosConsolidadoService.TamanhoPagina).ToList();
        }
        catch (Exception ex)
        {
            Erro = $"Erro ao carregar dados de CONSOLIDADO_VENDAS: {ex.Message}";
            Linhas = new List<LinhaConsolidadoMc>();
            TotalRegistros = 0;
            TotalValorVenda = 0m;
            TotalMc = 0m;
            UfsResumo = new();
        }

        if (Buscar == "1" && string.Equals(V, "graf", StringComparison.OrdinalIgnoreCase) && UfsResumo.Count == 0)
            V = "g";
    }

    public async Task<IActionResult> OnGetExportarAsync(CancellationToken cancellationToken)
    {
        if (Buscar != "1")
            return RedirectToPage(new { });

        Uf = string.IsNullOrWhiteSpace(Uf) ? null : Uf.Trim().ToUpperInvariant();
        NumeroEcommerce = string.IsNullOrWhiteSpace(NumeroEcommerce) ? null : NumeroEcommerce.Trim();

        if (!ValidarIntervaloDatasPedido(out var msgDatas))
        {
            TempData["ErroExport"] = msgDatas;
            return RedirectToPage(new { buscar = "1", di = DiIso, df = DfIso, uf = Uf, cliente = Cliente, numeroEcommerce = NumeroEcommerce, mcNegativa = McNegativa, p = P, v = V, ord = Ord, desc = Desc });
        }

        var filtro = new PedidosListagemFiltro(Di, Df, Uf ?? "", Cliente ?? "", NumeroEcommerce);
        List<LinhaConsolidadoMc> linhasExport;
        try
        {
            var todas = await ObterLinhasDoCacheOuBancoAsync(filtro, cancellationToken);
            linhasExport = AplicarOrdenacaoExibicao(todas);
        }
        catch (Exception ex)
        {
            TempData["ErroExport"] = ex.Message;
            return RedirectToPage(new { buscar = "1", di = DiIso, df = DfIso, uf = Uf, cliente = Cliente, numeroEcommerce = NumeroEcommerce, mcNegativa = McNegativa, p = P, v = V, ord = Ord, desc = Desc });
        }

        using var stream = new MemoryStream();
        using (var wb = new XLWorkbook())
        {
            var ws = wb.Worksheets.Add("Pedidos");
            ws.Cell(1, 1).Value = "Nº e-commerce";
            ws.Cell(1, 2).Value = "Data pedido";
            ws.Cell(1, 3).Value = "Cliente";
            ws.Cell(1, 4).Value = "UF";
            ws.Cell(1, 5).Value = "Valor venda";
            ws.Cell(1, 6).Value = "Taxa marketplace";
            ws.Cell(1, 7).Value = "Frete";
            ws.Cell(1, 8).Value = "ICMS";
            ws.Cell(1, 9).Value = "PIS";
            ws.Cell(1, 10).Value = "COFINS";
            ws.Cell(1, 11).Value = "DIFAL";
            ws.Cell(1, 12).Value = "Preço custo (itens)";
            ws.Cell(1, 13).Value = "MC";
            ws.Cell(1, 14).Value = "MC %";
            ws.Row(1).Style.Font.Bold = true;

            const string fmt = "#,##0.00";
            var r = 2;
            foreach (var linha in linhasExport)
            {
                ws.Cell(r, 1).Value = linha.NumeroEcommerce ?? string.Empty;
                if (linha.DataPedido.HasValue)
                {
                    ws.Cell(r, 2).Value = linha.DataPedido.Value;
                    ws.Cell(r, 2).Style.DateFormat.Format = "dd/MM/yyyy";
                }
                ws.Cell(r, 3).Value = linha.Dados.Cliente;
                ws.Cell(r, 4).Value = linha.Dados.UfVenda;
                ws.Cell(r, 5).Value = linha.Dados.ValorVenda;
                ws.Cell(r, 5).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 6).Value = linha.Dados.TaxaMarketplace;
                ws.Cell(r, 6).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 7).Value = linha.Dados.ValorFrete;
                ws.Cell(r, 7).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 8).Value = linha.Dados.Icms;
                ws.Cell(r, 8).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 9).Value = linha.Dados.Pis;
                ws.Cell(r, 9).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 10).Value = linha.Dados.Cofins;
                ws.Cell(r, 10).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 11).Value = linha.Dados.Difal;
                ws.Cell(r, 11).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 12).Value = linha.PrecoCustoTotal;
                ws.Cell(r, 12).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 13).Value = linha.Mc;
                ws.Cell(r, 13).Style.NumberFormat.Format = fmt;
                ws.Cell(r, 14).Value = PedidosViewFormat.McPercent(linha.Mc, linha.Dados.ValorVenda);
                ws.Cell(r, 14).Style.NumberFormat.Format = "0.00%";
                r++;
            }

            ws.Columns().AdjustToContents();
            wb.SaveAs(stream);
        }

        stream.Position = 0;
        var nome = $"Pedidos_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
        return File(stream.ToArray(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            nome);
    }

    public IEnumerable<int> PaginasParaExibir()
    {
        var total = TotalPaginas;
        if (total <= 0)
            yield break;

        const int maxBotoes = 9;
        if (total <= maxBotoes)
        {
            for (var i = 1; i <= total; i++)
                yield return i;
            yield break;
        }

        var end = Math.Min(total, PaginaEfetiva + maxBotoes / 2);
        var start = Math.Max(1, end - maxBotoes + 1);
        end = Math.Min(total, start + maxBotoes - 1);
        start = Math.Max(1, end - maxBotoes + 1);

        for (var i = start; i <= end; i++)
            yield return i;
    }

    public bool TemAlgumFiltro() =>
        Di.HasValue || Df.HasValue || !string.IsNullOrWhiteSpace(Uf) || !string.IsNullOrWhiteSpace(Cliente)
        || !string.IsNullOrWhiteSpace(NumeroEcommerce) || McNegativa;

    /// <summary>
    /// Quando ambas as datas estão preenchidas, exige data inicial &lt;= final e intervalo máximo de <see cref="MaxDiasIntervaloFiltroPedidos"/> dias (inclusive).
    /// </summary>
    private bool ValidarIntervaloDatasPedido(out string? mensagem)
    {
        mensagem = null;
        if (!Di.HasValue || !Df.HasValue)
            return true;

        var i = Di.Value.Date;
        var f = Df.Value.Date;
        if (i > f)
        {
            mensagem = "A data inicial não pode ser maior que a data final.";
            return false;
        }

        var diasInclusive = (f - i).Days + 1;
        if (diasInclusive > MaxDiasIntervaloFiltroPedidos)
        {
            mensagem = $"O intervalo entre as datas não pode ser maior que {MaxDiasIntervaloFiltroPedidos} dias.";
            return false;
        }

        return true;
    }

    private async Task<List<LinhaConsolidadoMc>> CarregarLinhasFiltradasAsync(
        PedidosListagemFiltro filtro,
        CancellationToken cancellationToken)
    {
        var linhas = await _pedidos.CarregarTodosParaExportAsync(filtro, cancellationToken);
        if (McNegativa)
            linhas = linhas.Where(l => l.Mc is < 0m).ToList();
        return linhas;
    }

    /// <summary>
    /// Reutiliza o resultado já carregado para o mesmo filtro (ordenar/paginar não dispara nova leitura do consolidado).
    /// </summary>
    private async Task<List<LinhaConsolidadoMc>> ObterLinhasDoCacheOuBancoAsync(
        PedidosListagemFiltro filtro,
        CancellationToken cancellationToken)
    {
        var key = BuildPedidosLinhasCacheKey(filtro, McNegativa);
        if (_cache.TryGetValue(key, out List<LinhaConsolidadoMc>? cached) && cached is { Count: > 0 })
            return cached;

        var linhas = await CarregarLinhasFiltradasAsync(filtro, cancellationToken);
        if (linhas.Count > 0)
        {
            _cache.Set(key, linhas, new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = PedidosLinhasCacheTtl
            });
        }

        return linhas;
    }

    private static string BuildPedidosLinhasCacheKey(PedidosListagemFiltro filtro, bool mcNegativa)
    {
        var raw = $"{filtro.DataInicio?.Ticks}|{filtro.DataFim?.Ticks}|{filtro.Uf}\0{filtro.Cliente}\0{filtro.NumeroEcommerce}\0{mcNegativa}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return "MCOE:pedidos-linhas:" + Convert.ToHexString(hash);
    }

    /// <summary>Ordenação só em memória: padrão por Id consolidação, ou coluna escolhida na grid.</summary>
    private List<LinhaConsolidadoMc> AplicarOrdenacaoExibicao(List<LinhaConsolidadoMc> todas) =>
        string.IsNullOrWhiteSpace(Ord)
            ? todas.OrderByDescending(x => x.Dados.IdConsolidacao).ToList()
            : OrdenarLinhas(todas, Ord, Desc);

    /// <summary>Valor de <c>desc</c> ao clicar no cabeçalho desta coluna (alterna se já for a ordenação ativa).</summary>
    public bool ProximoDesc(string coluna) =>
        string.Equals(Ord, coluna, StringComparison.OrdinalIgnoreCase) ? !Desc : false;

    /// <summary>Indicador ▲/▼ na coluna ativa.</summary>
    public string SortGlyph(string coluna) =>
        string.Equals(Ord, coluna, StringComparison.OrdinalIgnoreCase)
            ? (Desc ? "\u00a0▼" : "\u00a0▲")
            : "";

    private static List<LinhaConsolidadoMc> OrdenarLinhas(List<LinhaConsolidadoMc> linhas, string? ord, bool desc)
    {
        if (string.IsNullOrWhiteSpace(ord))
            return linhas;

        var key = ord.Trim().ToLowerInvariant();
        IOrderedEnumerable<LinhaConsolidadoMc>? ordered = key switch
        {
            "ecom" => desc
                ? linhas.OrderBy(x => string.IsNullOrWhiteSpace(x.NumeroEcommerce)).ThenByDescending(x => x.NumeroEcommerce, StringComparer.OrdinalIgnoreCase)
                : linhas.OrderBy(x => string.IsNullOrWhiteSpace(x.NumeroEcommerce)).ThenBy(x => x.NumeroEcommerce, StringComparer.OrdinalIgnoreCase),
            "dt" => desc
                ? linhas.OrderBy(x => !x.DataPedido.HasValue).ThenByDescending(x => x.DataPedido)
                : linhas.OrderBy(x => !x.DataPedido.HasValue).ThenBy(x => x.DataPedido),
            "cli" => desc
                ? linhas.OrderByDescending(x => x.Dados.Cliente, StringComparer.OrdinalIgnoreCase)
                : linhas.OrderBy(x => x.Dados.Cliente, StringComparer.OrdinalIgnoreCase),
            "uf" => desc
                ? linhas.OrderByDescending(x => x.Dados.UfVenda, StringComparer.OrdinalIgnoreCase)
                : linhas.OrderBy(x => x.Dados.UfVenda, StringComparer.OrdinalIgnoreCase),
            "vv" => desc
                ? linhas.OrderBy(x => x.Dados.ValorVenda.HasValue).ThenByDescending(x => x.Dados.ValorVenda)
                : linhas.OrderBy(x => !x.Dados.ValorVenda.HasValue).ThenBy(x => x.Dados.ValorVenda),
            "mp" => desc
                ? linhas.OrderBy(x => x.Dados.TaxaMarketplace.HasValue).ThenByDescending(x => x.Dados.TaxaMarketplace)
                : linhas.OrderBy(x => !x.Dados.TaxaMarketplace.HasValue).ThenBy(x => x.Dados.TaxaMarketplace),
            "fr" => desc
                ? linhas.OrderBy(x => x.Dados.ValorFrete.HasValue).ThenByDescending(x => x.Dados.ValorFrete)
                : linhas.OrderBy(x => !x.Dados.ValorFrete.HasValue).ThenBy(x => x.Dados.ValorFrete),
            "icms" => desc
                ? linhas.OrderBy(x => x.Dados.Icms.HasValue).ThenByDescending(x => x.Dados.Icms)
                : linhas.OrderBy(x => !x.Dados.Icms.HasValue).ThenBy(x => x.Dados.Icms),
            "pis" => desc
                ? linhas.OrderBy(x => x.Dados.Pis.HasValue).ThenByDescending(x => x.Dados.Pis)
                : linhas.OrderBy(x => !x.Dados.Pis.HasValue).ThenBy(x => x.Dados.Pis),
            "cofins" => desc
                ? linhas.OrderBy(x => x.Dados.Cofins.HasValue).ThenByDescending(x => x.Dados.Cofins)
                : linhas.OrderBy(x => !x.Dados.Cofins.HasValue).ThenBy(x => x.Dados.Cofins),
            "difal" => desc
                ? linhas.OrderBy(x => x.Dados.Difal.HasValue).ThenByDescending(x => x.Dados.Difal)
                : linhas.OrderBy(x => !x.Dados.Difal.HasValue).ThenBy(x => x.Dados.Difal),
            "custo" => desc
                ? linhas.OrderBy(x => x.PrecoCustoTotal.HasValue).ThenByDescending(x => x.PrecoCustoTotal)
                : linhas.OrderBy(x => !x.PrecoCustoTotal.HasValue).ThenBy(x => x.PrecoCustoTotal),
            "mc" => desc
                ? linhas.OrderBy(x => x.Mc.HasValue).ThenByDescending(x => x.Mc)
                : linhas.OrderBy(x => !x.Mc.HasValue).ThenBy(x => x.Mc),
            "mcp" => desc
                ? linhas.OrderBy(x => PedidosViewFormat.McPercent(x.Mc, x.Dados.ValorVenda).HasValue)
                    .ThenByDescending(x => PedidosViewFormat.McPercent(x.Mc, x.Dados.ValorVenda))
                : linhas.OrderBy(x => !PedidosViewFormat.McPercent(x.Mc, x.Dados.ValorVenda).HasValue)
                    .ThenBy(x => PedidosViewFormat.McPercent(x.Mc, x.Dados.ValorVenda)),
            _ => null
        };

        return ordered?.ToList() ?? linhas;
    }
}

public sealed record UfResumoPedidos(string Uf, int Quantidade, decimal TotalValorVenda);
