using System.Globalization;
using Microsoft.EntityFrameworkCore;
using MCOEWeb.Data;
using MCOEWeb.Data.Entities;

namespace MCOEWeb.Services;

// Limite seguro para Contains em SQL Server (parâmetros); consultas maiores são fatiadas.
internal static class PedidosConsultaBatch
{
    internal const int MaxIdsPorConsulta = 1500;
}

public record PedidosListagemFiltro(
    DateTime? DataInicio,
    DateTime? DataFim,
    string Uf,
    string Cliente,
    string? NumeroEcommerce = null);

/// <summary>
/// Linha de <see cref="ConsolidadoVendas"/> com e-commerce, custo e MC calculados (ex-Pedidos.razor).
/// </summary>
public sealed class LinhaConsolidadoMc
{
    public required ConsolidadoVendas Dados { get; init; }
    public decimal? Mc { get; init; }
    public string? NumeroEcommerce { get; init; }
    public decimal? PrecoCustoTotal { get; init; }
    /// <summary>Data do pedido em <c>PEDIDOS</c>, quando há vínculo nota → pedido.</summary>
    public DateTime? DataPedido { get; init; }
}

/// <summary>Item de <c>ItensPedido</c> para a tela de detalhe do consolidado.</summary>
public sealed class ItemPedidoDetalhe
{
    public string? Codigo { get; init; }
    public string? Descricao { get; init; }
    public string? Unidade { get; init; }
    public decimal? Quantidade { get; init; }
    public decimal? ValorUnitario { get; init; }
    public decimal? TotalLinha { get; init; }
    public decimal? PrecoCustoUnitario { get; init; }
    public decimal? PrecoCustoLinha { get; init; }
}

public class PedidosConsolidadoService
{
    private readonly OescribaDbContext _db;

    public PedidosConsolidadoService(OescribaDbContext db) => _db = db;

    public const int TamanhoPagina = 25;

    public async Task<(List<LinhaConsolidadoMc> Linhas, int TotalRegistros, int PaginaEfetiva)> CarregarPaginaAsync(
        PedidosListagemFiltro filtro,
        int paginaSolicitada,
        CancellationToken cancellationToken = default)
    {
        var q = BuildConsolidadosQueryAplicado(filtro);

        var totalRegistros = await q
            .Select(c => c.IdConsolidacao)
            .Distinct()
            .CountAsync(cancellationToken);

        if (totalRegistros == 0)
            return (new List<LinhaConsolidadoMc>(), 0, 1);

        var totalPaginas = (totalRegistros + TamanhoPagina - 1) / TamanhoPagina;
        var paginaAtual = Math.Clamp(paginaSolicitada, 1, totalPaginas);

        var skip = (paginaAtual - 1) * TamanhoPagina;

        var ids = await q
            .Select(c => c.IdConsolidacao)
            .Distinct()
            .OrderByDescending(id => id)
            .Skip(skip)
            .Take(TamanhoPagina)
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
            return (new List<LinhaConsolidadoMc>(), totalRegistros, paginaAtual);

        var consolidados = await _db.ConsolidadoVendas
            .AsNoTracking()
            .Where(c => ids.Contains(c.IdConsolidacao))
            .OrderByDescending(c => c.IdConsolidacao)
            .ToListAsync(cancellationToken);

        var linhas = await MontarLinhasComMargemAsync(consolidados, cancellationToken);
        return (linhas, totalRegistros, paginaAtual);
    }

    public async Task<List<LinhaConsolidadoMc>> CarregarTodosParaExportAsync(
        PedidosListagemFiltro filtro,
        CancellationToken cancellationToken = default)
    {
        var q = BuildConsolidadosQueryAplicado(filtro);
        // Uma única leitura dos consolidados do filtro (evita 2 round-trips ids + Contains).
        var consolidados = await q.TagWith("Pedidos:CarregarTodos consolidados").ToListAsync(cancellationToken);
        if (consolidados.Count == 0)
            return new List<LinhaConsolidadoMc>();

        if (consolidados.Count > 1)
        {
            consolidados = consolidados
                .GroupBy(c => c.IdConsolidacao)
                .Select(g => g.First())
                .ToList();
        }

        return await MontarLinhasComMargemAsync(consolidados, cancellationToken);
    }

    public async Task<LinhaConsolidadoMc?> ObterLinhaPorIdConsolidacaoAsync(
        int idConsolidacao,
        CancellationToken cancellationToken = default)
    {
        var c = await _db.ConsolidadoVendas.AsNoTracking()
            .FirstOrDefaultAsync(x => x.IdConsolidacao == idConsolidacao, cancellationToken);
        if (c is null)
            return null;
        var linhas = await MontarLinhasComMargemAsync(new List<ConsolidadoVendas> { c }, cancellationToken);
        return linhas.FirstOrDefault();
    }

    /// <summary>
    /// Itens de <c>ItensPedido</c> ligados à consolidação (nota → pedido Tiny → ID_PEDIDO interno).
    /// </summary>
    public async Task<List<ItemPedidoDetalhe>> ObterItensPorIdConsolidacaoAsync(
        int idConsolidacao,
        CancellationToken cancellationToken = default)
    {
        var idNota = await _db.ConsolidadoVendas.AsNoTracking()
            .Where(c => c.IdConsolidacao == idConsolidacao)
            .Select(c => (int?)c.IdNota)
            .FirstOrDefaultAsync(cancellationToken);
        if (idNota is null)
            return new List<ItemPedidoDetalhe>();

        var idTinyPedido = await _db.NotasFiscais.AsNoTracking()
            .Where(n => n.IdNotaFiscal == idNota.Value)
            .Select(n => (n.IdPedido ?? "").Trim())
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(idTinyPedido))
            return new List<ItemPedidoDetalhe>();

        var idPedidoInterno = await _db.Pedidos.AsNoTracking()
            .Where(p => p.IdTiny == idTinyPedido)
            .Select(p => (long?)p.IdPedido)
            .FirstOrDefaultAsync(cancellationToken);
        if (idPedidoInterno is null)
            return new List<ItemPedidoDetalhe>();

        var itens = await _db.ItensPedidos.AsNoTracking()
            .Where(i => i.IdPedido == idPedidoInterno.Value)
            .OrderBy(i => i.Id)
            .ToListAsync(cancellationToken);
        if (itens.Count == 0)
            return new List<ItemPedidoDetalhe>();

        var idsProdutoTiny = itens
            .Where(i => i.IdProduto.HasValue)
            .Select(i => i.IdProduto!.Value.ToString(CultureInfo.InvariantCulture))
            .Distinct()
            .ToList();

        var custoPorProduto = idsProdutoTiny.Count == 0
            ? new Dictionary<string, decimal>(StringComparer.Ordinal)
            : await _db.Produtos.AsNoTracking()
                .Where(p => idsProdutoTiny.Contains(p.IdProdutoTiny))
                .ToDictionaryAsync(p => p.IdProdutoTiny, p => p.PrecoCusto, StringComparer.Ordinal, cancellationToken);

        return itens.Select(i =>
        {
            var qtd = i.Quantidade ?? 0m;
            decimal? custoUnitario = null;
            if (i.IdProduto.HasValue)
            {
                var chave = i.IdProduto.Value.ToString(CultureInfo.InvariantCulture);
                if (custoPorProduto.TryGetValue(chave, out var custo))
                    custoUnitario = custo;
            }

            return new ItemPedidoDetalhe
            {
                Codigo = i.Codigo,
                Descricao = i.Descricao,
                Unidade = i.Unidade,
                Quantidade = i.Quantidade,
                ValorUnitario = i.ValorUnitario,
                TotalLinha = i.ValorUnitario.HasValue ? i.ValorUnitario.Value * qtd : null,
                PrecoCustoUnitario = custoUnitario,
                PrecoCustoLinha = custoUnitario.HasValue ? custoUnitario.Value * qtd : null
            };
        }).ToList();
    }

    public async Task<List<string>> ObterUfsDisponiveisAsync(CancellationToken cancellationToken = default)
    {
        return await _db.ConsolidadoVendas
            .AsNoTracking()
            .Select(c => c.UfVenda)
            .Where(uf => uf != null && uf != "")
            .Select(uf => uf!.Trim().ToUpper())
            .Where(uf => uf.Length == 2)
            .Distinct()
            .OrderBy(uf => uf)
            .ToListAsync(cancellationToken);
    }

    private IQueryable<ConsolidadoVendas> BuildConsolidadosQueryAplicado(PedidosListagemFiltro filtro)
    {
        var termoEcom = string.IsNullOrWhiteSpace(filtro.NumeroEcommerce)
            ? null
            : filtro.NumeroEcommerce.Trim();

        IQueryable<ConsolidadoVendas> q;

        if (TemFiltroDataPedido(filtro))
        {
            var (inicioDia, fimExclusivo) = ObterIntervaloDataPedido(filtro);
            q =
                from c in _db.ConsolidadoVendas.AsNoTracking()
                join nf in _db.NotasFiscais.AsNoTracking() on c.IdNota equals nf.IdNotaFiscal
                join ped in _db.Pedidos.AsNoTracking() on nf.IdPedido!.Trim() equals ped.IdTiny
                where ped.DataPedido >= inicioDia && ped.DataPedido < fimExclusivo
                    && (termoEcom == null || ped.NumeroEcommerce.Contains(termoEcom))
                select c;
        }
        else if (termoEcom != null)
        {
            q =
                from c in _db.ConsolidadoVendas.AsNoTracking()
                join nf in _db.NotasFiscais.AsNoTracking() on c.IdNota equals nf.IdNotaFiscal
                join ped in _db.Pedidos.AsNoTracking() on nf.IdPedido!.Trim() equals ped.IdTiny
                where ped.NumeroEcommerce.Contains(termoEcom)
                select c;
        }
        else
        {
            q = _db.ConsolidadoVendas.AsNoTracking();
        }

        if (!string.IsNullOrWhiteSpace(filtro.Cliente))
        {
            var termo = filtro.Cliente.Trim();
            q = q.Where(c => c.Cliente.Contains(termo));
        }

        if (!string.IsNullOrWhiteSpace(filtro.Uf))
        {
            var uf = NormalizarUf(filtro.Uf);
            if (uf.Length > 0)
                q = q.Where(c => c.UfVenda == uf);
        }

        return q;
    }

    private static bool TemFiltroDataPedido(PedidosListagemFiltro filtro) =>
        filtro.DataInicio.HasValue || filtro.DataFim.HasValue;

    private static (DateTime InicioDia, DateTime FimExclusivo) ObterIntervaloDataPedido(PedidosListagemFiltro filtro)
    {
        var i = filtro.DataInicio?.Date;
        var f = filtro.DataFim?.Date;
        DateTime inicio;
        DateTime fimInclusivo;
        if (i.HasValue && f.HasValue)
        {
            inicio = i.Value;
            fimInclusivo = f.Value;
            if (inicio > fimInclusivo)
                (inicio, fimInclusivo) = (fimInclusivo, inicio);
        }
        else if (i.HasValue)
        {
            inicio = i.Value;
            fimInclusivo = i.Value;
        }
        else
        {
            fimInclusivo = f!.Value;
            inicio = fimInclusivo;
        }

        return (inicio, fimInclusivo.AddDays(1));
    }

    private static string NormalizarUf(string uf)
    {
        var t = uf.Trim().ToUpperInvariant();
        return t.Length <= 2 ? t : t[..2];
    }

    private async Task<List<LinhaConsolidadoMc>> MontarLinhasComMargemAsync(
        List<ConsolidadoVendas> consolidados,
        CancellationToken cancellationToken)
    {
        if (consolidados.Count == 0)
            return new List<LinhaConsolidadoMc>();

        const int tamanhoChunk = PedidosConsultaBatch.MaxIdsPorConsulta;
        if (consolidados.Count <= tamanhoChunk)
            return await MontarLinhasComMargemEmLoteAsync(consolidados, cancellationToken);

        var resultado = new List<LinhaConsolidadoMc>(consolidados.Count);
        for (var i = 0; i < consolidados.Count; i += tamanhoChunk)
        {
            var n = Math.Min(tamanhoChunk, consolidados.Count - i);
            var chunk = consolidados.GetRange(i, n);
            resultado.AddRange(await MontarLinhasComMargemEmLoteAsync(chunk, cancellationToken));
        }

        return resultado;
    }

    private async Task<List<LinhaConsolidadoMc>> MontarLinhasComMargemEmLoteAsync(
        List<ConsolidadoVendas> consolidados,
        CancellationToken cancellationToken)
    {
        var idNotas = consolidados.Select(c => c.IdNota).Distinct().ToList();

        var notasList = await CarregarNotasFiscaisPorIdsAsync(idNotas, cancellationToken);

        var notaPorIdNota = notasList
            .GroupBy(n => n.IdNotaFiscal)
            .ToDictionary(g => g.Key, g => g.First());

        var idTinysPedido = notaPorIdNota.Values
            .Select(n => (n.IdPedido ?? "").Trim())
            .Where(s => s.Length > 0)
            .Distinct()
            .ToList();

        var pedidosList = idTinysPedido.Count == 0
            ? new List<Pedido>()
            : await CarregarPedidosPorIdTinyAsync(idTinysPedido, cancellationToken);

        var pedidoPorIdTiny = pedidosList
            .GroupBy(p => p.IdTiny)
            .ToDictionary(g => g.Key, g => g.First());

        var resultado = new List<LinhaConsolidadoMc>(consolidados.Count);

        foreach (var c in consolidados)
        {
            decimal? mc = null;
            decimal? precoCustoTotal = null;
            string? numeroEcommerce = null;
            DateTime? dataPedido = null;

            if (notaPorIdNota.TryGetValue(c.IdNota, out var nf))
            {
                var idTiny = (nf.IdPedido ?? "").Trim();
                if (idTiny.Length > 0 && pedidoPorIdTiny.TryGetValue(idTiny, out var ped))
                {
                    numeroEcommerce = string.IsNullOrWhiteSpace(ped.NumeroEcommerce) ? null : ped.NumeroEcommerce.Trim();
                    dataPedido = ped.DataPedido;
                    precoCustoTotal = c.PrecoCusto;
                    mc = CalcularMargemContribuicao(c, c.PrecoCusto ?? 0m);
                }
            }

            resultado.Add(new LinhaConsolidadoMc
            {
                Dados = c,
                Mc = mc,
                NumeroEcommerce = numeroEcommerce,
                PrecoCustoTotal = precoCustoTotal,
                DataPedido = dataPedido
            });
        }

        return resultado;
    }

    private async Task<List<NotaFiscal>> CarregarNotasFiscaisPorIdsAsync(
        List<int> idNotas,
        CancellationToken cancellationToken)
    {
        if (idNotas.Count == 0)
            return new List<NotaFiscal>();

        if (idNotas.Count <= PedidosConsultaBatch.MaxIdsPorConsulta)
        {
            return await _db.NotasFiscais
                .AsNoTracking()
                .TagWith("Pedidos:NotasFiscais")
                .Where(n => idNotas.Contains(n.IdNotaFiscal))
                .ToListAsync(cancellationToken);
        }

        var todas = new List<NotaFiscal>(idNotas.Count);
        foreach (var chunk in idNotas.Chunk(PedidosConsultaBatch.MaxIdsPorConsulta))
        {
            var l = await _db.NotasFiscais
                .AsNoTracking()
                .TagWith("Pedidos:NotasFiscais batch")
                .Where(n => chunk.Contains(n.IdNotaFiscal))
                .ToListAsync(cancellationToken);
            todas.AddRange(l);
        }

        return todas;
    }

    private async Task<List<Pedido>> CarregarPedidosPorIdTinyAsync(
        List<string> idTinysPedido,
        CancellationToken cancellationToken)
    {
        if (idTinysPedido.Count <= PedidosConsultaBatch.MaxIdsPorConsulta)
        {
            return await _db.Pedidos
                .AsNoTracking()
                .TagWith("Pedidos:Pedidos")
                .Where(p => idTinysPedido.Contains(p.IdTiny))
                .ToListAsync(cancellationToken);
        }

        var todas = new List<Pedido>(idTinysPedido.Count);
        foreach (var chunk in idTinysPedido.Chunk(PedidosConsultaBatch.MaxIdsPorConsulta))
        {
            var l = await _db.Pedidos
                .AsNoTracking()
                .TagWith("Pedidos:Pedidos batch")
                .Where(p => chunk.Contains(p.IdTiny))
                .ToListAsync(cancellationToken);
            todas.AddRange(l);
        }

        return todas;
    }

    private static decimal CalcularMargemContribuicao(ConsolidadoVendas a, decimal somaPrecoCustoProdutos)
    {
        var vv = a.ValorVenda ?? 0m;
        var taxa = a.TaxaMarketplace ?? 0m;
        var frete = a.ValorFrete ?? 0m;
        var icms = a.Icms ?? 0m;
        var pis = a.Pis ?? 0m;
        var cofins = a.Cofins ?? 0m;
        var difal = a.Difal ?? 0m;

        return vv - (taxa + icms + pis + cofins + difal + somaPrecoCustoProdutos);
    }
}

public static class PedidosViewFormat
{
    public static string Currency(decimal? valor) =>
        valor.HasValue ? valor.Value.ToString("C2", CultureInfo.GetCultureInfo("pt-BR")) : "-";

    public static string Mc(decimal? valor) =>
        valor.HasValue ? valor.Value.ToString("C2", CultureInfo.GetCultureInfo("pt-BR")) : "-";

    public static decimal? McPercent(decimal? mc, decimal? valorVenda)
    {
        if (!mc.HasValue || !valorVenda.HasValue || valorVenda.Value == 0m)
            return null;
        return (mc.Value / valorVenda.Value) * 100m;
    }

    public static string Percent(decimal? valor) =>
        valor.HasValue
            ? valor.Value.ToString("N2", CultureInfo.GetCultureInfo("pt-BR")) + "%"
            : "-";

    public static string Texto(string? valor) =>
        string.IsNullOrWhiteSpace(valor) ? "-" : valor;

    public static string DataPedido(DateTime? valor) =>
        valor.HasValue ? valor.Value.ToString("dd/MM/yyyy", CultureInfo.GetCultureInfo("pt-BR")) : "-";

    public static string Quantidade(decimal? valor) =>
        valor.HasValue ? valor.Value.ToString("N2", CultureInfo.GetCultureInfo("pt-BR")) : "-";

    public static string? RowClassMc(decimal? mc) =>
        mc is < 0m ? "table-danger" : null;

    public static string? CardClassMc(decimal? mc) =>
        mc is < 0m ? "border-danger" : "border-light";
}
