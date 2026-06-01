using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using MCOEWeb.Data;
using MCOEWeb.Data.Entities;
using MCOEWeb.Services;

namespace MCOEWeb.Pages;

public class SincronizacaoModel : PageModel
{
    private static readonly JsonSerializerOptions JsonSse = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly PedidosSincronizacaoService _sincPedidos;
    private readonly ProdutosSincronizacaoService _sincProdutos;
    private readonly IConfiguration _configuration;
    private readonly OescribaDbContext _db;

    public SincronizacaoModel(
        PedidosSincronizacaoService sincPedidos,
        ProdutosSincronizacaoService sincProdutos,
        IConfiguration configuration,
        OescribaDbContext db)
    {
        _sincPedidos = sincPedidos;
        _sincProdutos = sincProdutos;
        _configuration = configuration;
        _db = db;
    }

    [BindProperty]
    public DateTime? DataInicioSincronizacao { get; set; }

    [BindProperty]
    public DateTime? DataFimSincronizacao { get; set; }

    [BindProperty]
    public bool SincronizarPedidos { get; set; } = true;

    [BindProperty]
    public bool SincronizarProdutos { get; set; }

    public string? Erro { get; set; }
    public string MensagemStatus { get; set; } = "Aguardando.";
    public SincronizacaoPedidosResultado? UltimoResultadoPedidos { get; set; }
    public ProdutosSincronizacaoResultado? ResultadoProdutos { get; set; }
    public DateTime? UltimaDataSincPedidos { get; set; }
    public DateTime? UltimaDataSincProdutos { get; set; }

    public async Task OnGetAsync()
    {
        DataInicioSincronizacao ??= DateTime.Today;
        DataFimSincronizacao ??= DateTime.Today;
        await CarregarUltimasDatasAsync();
    }

    public async Task OnPostAsync(CancellationToken cancellationToken)
    {
        Erro = null;
        UltimoResultadoPedidos = null;
        ResultadoProdutos = null;
        MensagemStatus = "Processando…";

        var pre = ValidarAntesDeExecutar();
        if (pre is { } errPre)
        {
            Erro = errPre;
            MensagemStatus = "Aguardando.";
            await CarregarUltimasDatasAsync();
            return;
        }

        var marcouPedidos = SincronizarPedidos;
        var marcouProdutos = SincronizarProdutos;

        var progressoUi = new Progress<SincronizacaoProgresso>(p => { MensagemStatus = p.Mensagem; });

        var (pedidos, produtos, erroSinc) = await ExecutarSincronizacaoAsync(
            ObterTokenTinyConfigurado(),
            DataInicioSincronizacao!.Value,
            DataFimSincronizacao!.Value,
            marcouPedidos,
            marcouProdutos,
            progressoUi,
            cancellationToken);

        UltimoResultadoPedidos = pedidos;
        ResultadoProdutos = produtos;
        Erro = erroSinc;
        MensagemStatus = erroSinc is not null ? "Erro." : "Concluído.";

        await RegistrarSincronizacaoEhRecarregarDatasAsync(marcouPedidos, marcouProdutos, cancellationToken);
    }

    /// <summary>POST com <c>handler=Sse</c>: envia progresso em tempo real (text/event-stream).</summary>
    public async Task OnPostSseAsync(CancellationToken cancellationToken)
    {
        var pre = ValidarAntesDeExecutar();
        if (pre is { } err)
        {
            Response.ContentType = "application/json; charset=utf-8";
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsync(JsonSerializer.Serialize(new { erro = err }, JsonSse), cancellationToken);
            return;
        }

        var marcouPedidos = SincronizarPedidos;
        var marcouProdutos = SincronizarProdutos;

        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers.Append("X-Accel-Buffering", "no");
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var channel = Channel.CreateUnbounded<SincronizacaoProgresso>();
        var progressoUi = new Progress<SincronizacaoProgresso>(p => { channel.Writer.TryWrite(p); });

        async Task BombeiarProgressoAsync()
        {
            await foreach (var p in channel.Reader.ReadAllAsync(cancellationToken))
            {
                var line = JsonSerializer.Serialize(new
                {
                    percentual = p.Percentual,
                    mensagem = p.Mensagem,
                    reiniciarBarra = p.ReiniciarBarra
                }, JsonSse);
                await Response.WriteAsync($"data: {line}\n\n", cancellationToken);
                await Response.Body.FlushAsync(cancellationToken);
            }
        }

        var bomba = BombeiarProgressoAsync();

        SincronizacaoPedidosResultado? pedidos = null;
        ProdutosSincronizacaoResultado? produtos = null;
        string? erroSinc = null;

        try
        {
            (pedidos, produtos, erroSinc) = await ExecutarSincronizacaoAsync(
                ObterTokenTinyConfigurado(),
                DataInicioSincronizacao!.Value,
                DataFimSincronizacao!.Value,
                marcouPedidos,
                marcouProdutos,
                progressoUi,
                cancellationToken);
        }
        finally
        {
            channel.Writer.Complete();
            await bomba;
        }

        try
        {
            _db.Sincronizacoes.Add(new Sincronizacao
            {
                DataSincronizacao = DateTime.Now,
                Pedidos = marcouPedidos,
                Produtos = marcouProdutos
            });
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exReg)
        {
            var msg = $"Falha ao gravar registro em SINCRONIZACOES: {exReg.Message}";
            erroSinc = string.IsNullOrEmpty(erroSinc) ? msg : $"{erroSinc} {msg}";
        }

        await CarregarUltimasDatasAsync();

        var final = new
        {
            done = true,
            erro = erroSinc,
            pedidos,
            produtos,
            ultimaDataSincPedidos = UltimaDataSincPedidos,
            ultimaDataSincProdutos = UltimaDataSincProdutos
        };
        var finalJson = JsonSerializer.Serialize(final, JsonSse);
        await Response.WriteAsync($"data: {finalJson}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private string? ValidarAntesDeExecutar()
    {
        if (DataInicioSincronizacao is null || DataFimSincronizacao is null)
            return "Informe a data inicial e final da sincronização.";
        if (string.IsNullOrWhiteSpace(ObterTokenTinyConfigurado()))
            return "Configure TinyApi:Token no appsettings.";
        if (!SincronizarPedidos && !SincronizarProdutos)
            return "Marque ao menos uma opção: Sincronizar pedidos ou Sincronizar produtos.";
        return null;
    }

    private string ObterTokenTinyConfigurado() =>
        (_configuration["TinyApi:Token"] ?? "").Trim();

    private async Task<(SincronizacaoPedidosResultado? Pedidos, ProdutosSincronizacaoResultado? Produtos, string? ErroSinc)> ExecutarSincronizacaoAsync(
        string token,
        DateTime dataInicioSinc,
        DateTime dataFimSinc,
        bool marcouPedidos,
        bool marcouProdutos,
        IProgress<SincronizacaoProgresso> progressoUi,
        CancellationToken cancellationToken)
    {
        try
        {
            var (inicio, fim) = NormalizarIntervalo(dataInicioSinc, dataFimSinc);
            var pedidosEProdutos = marcouPedidos && marcouProdutos;
            var dias = (fim - inicio).Days + 1;

            SincronizacaoPedidosResultado? acumuladoPedidos = null;
            if (marcouPedidos)
            {
                for (var i = 0; i < dias; i++)
                {
                    var dia = inicio.AddDays(i);
                    var progressoPedidosEtapa = CriarProgressoPedidosFaixa(
                        progressoUi,
                        pedidosEProdutos,
                        i,
                        dias,
                        dia);

                    var resultadoDia = await _sincPedidos.SincronizarPorDataAsync(
                        token,
                        dia,
                        progressoPedidosEtapa,
                        cancellationToken);

                    acumuladoPedidos = SomarResultadosPedidos(acumuladoPedidos, resultadoDia);
                }
            }

            ProdutosSincronizacaoResultado? resultadoProdutos = null;
            if (marcouProdutos)
            {
                resultadoProdutos = await _sincProdutos.SincronizarDoTinyAsync(
                    token,
                    progressoUi,
                    pedidosEProdutos ? 50 : 0,
                    pedidosEProdutos ? 50 : 100,
                    cancellationToken);
            }

            progressoUi.Report(new SincronizacaoProgresso(100, "Concluído."));
            return (acumuladoPedidos, resultadoProdutos, null);
        }
        catch (Exception ex)
        {
            progressoUi.Report(new SincronizacaoProgresso(100, "Erro."));
            return (null, null, ex.Message);
        }
    }

    private static (DateTime Inicio, DateTime Fim) NormalizarIntervalo(DateTime inicio, DateTime fim)
    {
        var di = inicio.Date;
        var df = fim.Date;
        return di <= df ? (di, df) : (df, di);
    }

    private static IProgress<SincronizacaoProgresso> CriarProgressoPedidosFaixa(
        IProgress<SincronizacaoProgresso> progressoUi,
        bool pedidosEProdutos,
        int indiceDia,
        int totalDias,
        DateTime dia)
    {
        if (!pedidosEProdutos)
        {
            var basePct = indiceDia * 100m / totalDias;
            var span = 100m / totalDias;
            return new Progress<SincronizacaoProgresso>(p =>
            {
                var pct = basePct + (p.Percentual * span / 100m);
                progressoUi.Report(new SincronizacaoProgresso(
                    (int)Math.Clamp(pct, 0m, 100m),
                    $"[{dia:dd/MM/yyyy}] {p.Mensagem}",
                    p.ReiniciarBarra));
            });
        }

        var basePctProdutos = indiceDia * 50m / totalDias;
        var spanProdutos = 50m / totalDias;
        return new Progress<SincronizacaoProgresso>(p =>
        {
            var pct = basePctProdutos + (p.Percentual * spanProdutos / 100m);
            progressoUi.Report(new SincronizacaoProgresso(
                (int)Math.Clamp(pct, 0m, 50m),
                $"[{dia:dd/MM/yyyy}] {p.Mensagem}",
                p.ReiniciarBarra));
        });
    }

    private static SincronizacaoPedidosResultado SomarResultadosPedidos(
        SincronizacaoPedidosResultado? acumulado,
        SincronizacaoPedidosResultado atual)
    {
        if (acumulado is null)
            return atual;

        return new SincronizacaoPedidosResultado(
            Inseridos: acumulado.Inseridos + atual.Inseridos,
            JaExistiamNoBanco: acumulado.JaExistiamNoBanco + atual.JaExistiamNoBanco,
            IgnoradosSemId: acumulado.IgnoradosSemId + atual.IgnoradosSemId,
            TotalRecebidos: acumulado.TotalRecebidos + atual.TotalRecebidos,
            NotasFiscaisInseridas: acumulado.NotasFiscaisInseridas + atual.NotasFiscaisInseridas,
            NotasFiscaisIgnoradasSemNumeroEcommerce: acumulado.NotasFiscaisIgnoradasSemNumeroEcommerce + atual.NotasFiscaisIgnoradasSemNumeroEcommerce,
            NotasFiscaisSemNotaNaAPI: acumulado.NotasFiscaisSemNotaNaAPI + atual.NotasFiscaisSemNotaNaAPI,
            NotasFiscaisIgnoradasDuplicadaOuErro: acumulado.NotasFiscaisIgnoradasDuplicadaOuErro + atual.NotasFiscaisIgnoradasDuplicadaOuErro,
            ItensPedidoInseridos: acumulado.ItensPedidoInseridos + atual.ItensPedidoInseridos,
            DetalhesPedidoSemRespostaOk: acumulado.DetalhesPedidoSemRespostaOk + atual.DetalhesPedidoSemRespostaOk,
            ConsolidadoVendasInseridas: acumulado.ConsolidadoVendasInseridas + atual.ConsolidadoVendasInseridas,
            ConsolidadoVendasNaoProcessadas: acumulado.ConsolidadoVendasNaoProcessadas + atual.ConsolidadoVendasNaoProcessadas,
            MercadoLivreConsolidadosAtualizados: acumulado.MercadoLivreConsolidadosAtualizados + atual.MercadoLivreConsolidadosAtualizados,
            MercadoLivrePulados: acumulado.MercadoLivrePulados + atual.MercadoLivrePulados,
            MercadoLivreErros: acumulado.MercadoLivreErros + atual.MercadoLivreErros);
    }

    private async Task RegistrarSincronizacaoEhRecarregarDatasAsync(
        bool marcouPedidos,
        bool marcouProdutos,
        CancellationToken cancellationToken)
    {
        try
        {
            _db.Sincronizacoes.Add(new Sincronizacao
            {
                DataSincronizacao = DateTime.Now,
                Pedidos = marcouPedidos,
                Produtos = marcouProdutos
            });
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exReg)
        {
            var msg = $"Falha ao gravar registro em SINCRONIZACOES: {exReg.Message}";
            Erro = string.IsNullOrEmpty(Erro) ? msg : $"{Erro} {msg}";
        }

        await CarregarUltimasDatasAsync();
    }

    private async Task CarregarUltimasDatasAsync()
    {
        UltimaDataSincPedidos = await _db.Sincronizacoes.AsNoTracking()
            .Where(s => s.Pedidos)
            .OrderByDescending(s => s.DataSincronizacao)
            .Select(s => (DateTime?)s.DataSincronizacao)
            .FirstOrDefaultAsync();

        UltimaDataSincProdutos = await _db.Sincronizacoes.AsNoTracking()
            .Where(s => s.Produtos)
            .OrderByDescending(s => s.DataSincronizacao)
            .Select(s => (DateTime?)s.DataSincronizacao)
            .FirstOrDefaultAsync();
    }

    public static string FormatarDataUltimaSinc(DateTime? data) =>
        data is { } d ? d.ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("pt-BR")) : "—";
}
