using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ControleAcesso.Data;
using ControleAcesso.Hikvision;
using ControleAcesso.Sync;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace ControleAcesso.Api;

public record LoginReq(string Usuario, string Senha);
public record DispositivoReq(string Nome, string Ip, int? Porta, string Usuario, string? Senha, bool Ativo = true,
    List<string>? Eventos = null, bool? EnviarCartoes = null, bool? EnviarTags = null);
public record RegraReq(string Nome, int NumeroEquipamento, Dictionary<string, List<string[]>> Horarios);
public record CartaoReq(string Numero, string? Descricao);
public record VeiculoReq(string Placa, string? Marca, string? Modelo, string? Cor, string? Tag);
public record PessoaReq(string? EmployeeNo, string Nome, string? Documento, string? Unidade, string? Tipo,
    int? RegraId, DateTime? ValidoDe, DateTime? ValidoAte, bool Ativo = true,
    List<CartaoReq>? Cartoes = null, List<VeiculoReq>? Veiculos = null,
    bool? TodosDispositivos = null, List<int>? Dispositivos = null);
public record ConfigEventosReq(string? IpServidor);
public record OperadorReq(string? Login, string Nome, string Perfil, string? Senha, bool Ativo = true);
public record TrocaSenhaReq(string Atual, string Nova);

public static partial class Endpoints
{
    /// <summary>IPs que mandaram eventos mas não estão cadastrados (para mostrar o aviso na tela).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Quando, int Qtd)> IpsDesconhecidos = new();

    /// <summary>Últimos dados brutos recebidos de cada dispositivo (diagnóstico "Ver o que chegou").</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentQueue<object>> Brutos = new();

    private static void GuardarBruto(int dispositivoId, string json, string resultado)
    {
        var fila = Brutos.GetOrAdd(dispositivoId, _ => new());
        fila.Enqueue(new { quando = DateTime.Now, resultado, dados = json.Length > 3000 ? json[..3000] + " …" : json });
        while (fila.Count > 50) fila.TryDequeue(out _);
    }
    public const string CaminhoEventos = "/api/eventos/hik";

    private static IResult Erro(string msg, int status = 400) => Results.Json(new { erro = msg }, statusCode: status);

    public static void Mapear(WebApplication app)
    {
        MapearLogin(app);
        var api = app.MapGroup("/api").RequireAuthorization(Politicas.Portaria);
        MapearResumo(api);
        MapearDispositivos(api);
        MapearRegras(api);
        MapearPessoas(api);
        MapearEventos(app, api);
        MapearFila(api);
        MapearOperadores(api);
        MapearAuditoria(api);
    }

    // ================================================================= login

    public static async Task Entrar(HttpContext ctx, Operador op)
    {
        var id = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, op.Id.ToString()),
            new Claim(ClaimTypes.Name, op.Login),
            new Claim(ClaimTypes.Role, op.Perfil),
            new Claim("carimbo", op.Carimbo)
        }, CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(id));
    }

    private static object DtoMe(Operador op) => new
    {
        usuario = op.Login, op.Nome, op.Perfil, op.TrocarSenha
    };

    private static void MapearLogin(WebApplication app)
    {
        app.MapPost("/api/login", async (LoginReq req, HttpContext ctx, AppDb db) =>
        {
            var login = (req.Usuario ?? "").Trim().ToLowerInvariant();
            var op = await db.Operadores.FirstOrDefaultAsync(o => o.Login == login);
            if (op == null || !op.Ativo || !Senhas.Verificar(req.Senha ?? "", op.SenhaHash))
            {
                await Auditar.Registrar(db, ctx, "Login recusado", op == null ? "usuário inexistente" : !op.Ativo ? "usuário inativo" : "senha errada", login);
                await Task.Delay(800);   // dificulta tentativa e erro
                return Erro("Usuário ou senha inválidos.", 401);
            }
            op.UltimoAcesso = DateTime.Now;
            await Auditar.Registrar(db, ctx, "Login", null, op.Login);
            await Entrar(ctx, op);
            return Results.Ok(DtoMe(op));
        });

        app.MapPost("/api/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok();
        });

        app.MapGet("/api/me", async (ClaimsPrincipal u, AppDb db) =>
        {
            var op = await db.Operadores.FindAsync(Auditar.IdOperador(u));
            return op == null ? Results.Unauthorized() : Results.Ok(DtoMe(op));
        }).RequireAuthorization(Politicas.Portaria);

        app.MapPost("/api/minha-senha", async (TrocaSenhaReq req, HttpContext ctx, AppDb db) =>
        {
            var op = await db.Operadores.FindAsync(Auditar.IdOperador(ctx.User));
            if (op == null) return Results.Unauthorized();
            if (!Senhas.Verificar(req.Atual ?? "", op.SenhaHash)) return Erro("Senha atual incorreta.");
            var erro = Senhas.Validar(req.Nova);
            if (erro != null) return Erro(erro);
            if (req.Nova == req.Atual) return Erro("A nova senha precisa ser diferente da atual.");
            op.SenhaHash = Senhas.Hash(req.Nova);
            op.TrocarSenha = false;
            op.Carimbo = Guid.NewGuid().ToString("N");   // derruba outras sessões abertas
            await Auditar.Registrar(db, ctx, "Trocou a própria senha");
            await Entrar(ctx, op);                       // renova a sessão atual
            return Results.Ok(DtoMe(op));
        }).RequireAuthorization(Politicas.Portaria);
    }

    // ================================================================= resumo

    private static void MapearResumo(RouteGroupBuilder api)
    {
        api.MapGet("/resumo", async (AppDb db) =>
        {
            var hoje = DateTime.Today;
            var online = DateTime.Now.AddMinutes(-10);
            return Results.Ok(new
            {
                pessoas = await db.Pessoas.CountAsync(),
                pessoasAtivas = await db.Pessoas.CountAsync(p => p.Ativo),
                dispositivos = await db.Dispositivos.CountAsync(),
                dispositivosComErro = await db.Dispositivos.CountAsync(d => d.Ativo && d.UltimoErro != null),
                filaPendente = await db.Fila.CountAsync(j => j.Status == StatusJob.Pendente),
                filaErro = await db.Fila.CountAsync(j => j.Status == StatusJob.Erro),
                eventosHoje = await db.Eventos.CountAsync(e => e.DataHora >= hoje),
                negadosHoje = await db.Eventos.CountAsync(e => e.DataHora >= hoje && e.Liberado == false),
                alertasPortaHoje = await db.Eventos.CountAsync(e => e.DataHora >= hoje &&
                    (e.Categoria == "porta_tempo" || e.Categoria == "porta_forcada"))
            });
        });
    }

    // ================================================================= dispositivos

    private static object Dto(Dispositivo d) => new
    {
        d.Id, d.Nome, d.Ip, d.Porta, d.Usuario, d.Ativo, d.Modelo, d.NumeroSerie, d.UltimoContato, d.UltimoErro,
        d.EnviarCartoes, d.EnviarTags, d.UltimoEventoRecebido, d.RelogioDiferencaSeg, d.RelogioMedidoEm,
        eventos = string.IsNullOrWhiteSpace(d.EventosFiltro)
            ? TraducaoEventos.Tipos.Select(t => t.Chave).ToArray()
            : d.EventosFiltro.Split(',')
    };

    /// <summary>Lista de tipos marcados -> texto salvo no banco (null = todos).</summary>
    private static (string? Filtro, string? Erro) FiltroEventos(List<string>? tipos)
    {
        if (tipos == null) return (null, null);
        var t = tipos.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToList();
        if (t.Count == 0) return (null, "Marque pelo menos um tipo de evento.");
        var invalido = t.FirstOrDefault(x => !TraducaoEventos.TipoValido(x));
        if (invalido != null) return (null, $"Tipo de evento inválido: {invalido}");
        return (t.Count == TraducaoEventos.Tipos.Length ? null : string.Join(",", t), null);
    }

    private static string NomesTipos(string? filtro) =>
        string.IsNullOrWhiteSpace(filtro) ? "todos" :
        string.Join(", ", filtro.Split(',').Select(k => TraducaoEventos.Tipos.FirstOrDefault(t => t.Chave == k).Nome ?? k));

    private static void MapearDispositivos(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/dispositivos");
        var adm = g.MapGroup("").RequireAuthorization(Politicas.Admin);

        g.MapGet("/", async (AppDb db) =>
            Results.Ok((await db.Dispositivos.OrderBy(d => d.Nome).ToListAsync()).Select(Dto)));

        adm.MapPost("/", async (DispositivoReq req, AppDb db, Equipamentos eq, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(req.Nome) || string.IsNullOrWhiteSpace(req.Ip))
                return Erro("Informe nome e IP.");
            if (string.IsNullOrEmpty(req.Senha)) return Erro("Informe a senha do equipamento.");
            if (await db.Dispositivos.AnyAsync(d => d.Ip == req.Ip.Trim()))
                return Erro("Já existe um dispositivo com esse IP.");
            var (filtro, erroFiltro) = FiltroEventos(req.Eventos);
            if (erroFiltro != null) return Erro(erroFiltro);
            var d = new Dispositivo
            {
                Nome = req.Nome.Trim(), Ip = req.Ip.Trim(), Porta = req.Porta ?? 80,
                Usuario = req.Usuario.Trim(), SenhaProtegida = eq.Proteger(req.Senha), Ativo = req.Ativo,
                EventosFiltro = filtro, EnviarCartoes = req.EnviarCartoes ?? true, EnviarTags = req.EnviarTags ?? false
            };
            db.Dispositivos.Add(d);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Dispositivo cadastrado", $"{d.Nome} ({d.Ip}), eventos: {NomesTipos(d.EventosFiltro)}");
            return Results.Ok(Dto(d));
        });

        adm.MapPut("/{id:int}", async (int id, DispositivoReq req, AppDb db, Equipamentos eq, HttpContext ctx) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            if (await db.Dispositivos.AnyAsync(x => x.Ip == req.Ip.Trim() && x.Id != id))
                return Erro("Já existe outro dispositivo com esse IP.");
            d.Nome = req.Nome.Trim();
            d.Ip = req.Ip.Trim();
            d.Porta = req.Porta ?? 80;
            var (filtro, erroFiltro) = FiltroEventos(req.Eventos);
            if (erroFiltro != null) return Erro(erroFiltro);
            d.Usuario = req.Usuario.Trim();
            d.Ativo = req.Ativo;
            if (req.Eventos != null) d.EventosFiltro = filtro;
            var credenciaisMudaram = (req.EnviarCartoes.HasValue && req.EnviarCartoes != d.EnviarCartoes) ||
                                     (req.EnviarTags.HasValue && req.EnviarTags != d.EnviarTags);
            if (req.EnviarCartoes.HasValue) d.EnviarCartoes = req.EnviarCartoes.Value;
            if (req.EnviarTags.HasValue) d.EnviarTags = req.EnviarTags.Value;
            if (!string.IsNullOrEmpty(req.Senha)) d.SenhaProtegida = eq.Proteger(req.Senha);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Dispositivo alterado",
                $"{d.Nome} ({d.Ip}), eventos: {NomesTipos(d.EventosFiltro)}, cartões: {(d.EnviarCartoes ? "sim" : "não")}, " +
                $"TAGs: {(d.EnviarTags ? "sim" : "não")}{(string.IsNullOrEmpty(req.Senha) ? "" : ", senha trocada")}");
            // Mudou o que vai para o equipamento: reenvia as pessoas para acertar os cartões
            if (credenciaisMudaram && d.Ativo) await Fila.SincronizarTudo(db, d.Id);
            return Results.Ok(Dto(d));
        });

        adm.MapDelete("/{id:int}", async (int id, AppDb db, HttpContext ctx) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            await db.Fila.Where(j => j.DispositivoId == id).ExecuteDeleteAsync();
            db.Dispositivos.Remove(d);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Dispositivo excluído", $"{d.Nome} ({d.Ip})");
            return Results.Ok();
        });

        adm.MapPost("/{id:int}/testar", async (int id, AppDb db, Equipamentos eq) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            try
            {
                using var hik = eq.Cliente(d, TimeSpan.FromSeconds(8));
                var info = await hik.InfoAsync();
                await MedirRelogio(hik, d);
                d.Modelo = info.Modelo;
                d.NumeroSerie = info.NumeroSerie;
                d.UltimoContato = DateTime.Now;
                d.UltimoErro = null;
                await db.SaveChangesAsync();
                return Results.Ok(new { ok = true, info });
            }
            catch (HikException e)
            {
                d.UltimoErro = e.Message;
                await db.SaveChangesAsync();
                return Erro(e.Message);
            }
        });

        adm.MapPost("/{id:int}/sincronizar", async (int id, AppDb db, HttpContext ctx) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            await Fila.SincronizarTudo(db, id);
            await Auditar.Registrar(db, ctx, "Sincronizar tudo", d.Nome);
            return Results.Ok(new { pendentes = await db.Fila.CountAsync(j => j.DispositivoId == id && j.Status == StatusJob.Pendente) });
        });

        adm.MapPost("/{id:int}/acertar-relogio", async (int id, AppDb db, Equipamentos eq, HttpContext ctx) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            try
            {
                using var hik = eq.Cliente(d, TimeSpan.FromSeconds(8));
                var antes = d.RelogioDiferencaSeg;
                await hik.AcertarRelogioAsync();
                await MedirRelogio(hik, d);
                await db.SaveChangesAsync();
                await Auditar.Registrar(db, ctx, "Acertou relógio do dispositivo",
                    $"{d.Nome}: diferença antes {(antes == null ? "não medida" : antes + " s")}, depois {d.RelogioDiferencaSeg} s");
                return Results.Ok(new { diferencaSeg = d.RelogioDiferencaSeg });
            }
            catch (HikException e) { return Erro(e.Message); }
        });

        adm.MapGet("/{id:int}/recebidos", (int id) =>
            Results.Ok(Brutos.TryGetValue(id, out var f) ? f.Reverse().ToArray() : Array.Empty<object>()));

        adm.MapGet("/ips-desconhecidos", () =>
        {
            var limite = DateTime.Now.AddHours(-24);
            foreach (var k in IpsDesconhecidos.Where(x => x.Value.Quando < limite).Select(x => x.Key).ToList())
                IpsDesconhecidos.TryRemove(k, out _);
            return Results.Ok(IpsDesconhecidos.OrderByDescending(x => x.Value.Quando)
                .Select(x => new { ip = x.Key, quando = x.Value.Quando, qtd = x.Value.Qtd }));
        });

        g.MapPost("/{id:int}/abrir-porta", async (int id, AppDb db, Equipamentos eq, HttpContext ctx) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            try
            {
                using var hik = eq.Cliente(d, TimeSpan.FromSeconds(8));
                await hik.AbrirPortaAsync();
                // Nem todo facial avisa a abertura remota por evento: registramos aqui, com o operador
                if (TraducaoEventos.Aceita(d, "remoto"))
                    db.Eventos.Add(new Evento
                    {
                        DispositivoId = d.Id, DispositivoNome = d.Nome, DataHora = DateTime.Now, Major = 3, Minor = 1024,
                        Descricao = $"Porta aberta pelo painel ({Auditar.Quem(ctx)})", Categoria = "remoto", Origem = "painel"
                    });
                await Auditar.Registrar(db, ctx, "Abriu porta", d.Nome);
                return Results.Ok();
            }
            catch (HikException e)
            {
                await Auditar.Registrar(db, ctx, "Abrir porta falhou", $"{d.Nome}: {e.Message}");
                return Erro(e.Message);
            }
        });

        adm.MapPost("/{id:int}/configurar-eventos", async (int id, ConfigEventosReq req, AppDb db, Equipamentos eq, HttpContext ctx) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            var ipServidor = string.IsNullOrWhiteSpace(req.IpServidor) ? IpLocalPara(d.Ip) : req.IpServidor.Trim();
            if (ipServidor == null) return Erro("Não consegui descobrir o IP deste servidor. Informe manualmente.");
            try
            {
                using var hik = eq.Cliente(d, TimeSpan.FromSeconds(10));
                var r = await hik.ConfigurarEnvioEventosAsync(ipServidor, ctx.Connection.LocalPort, CaminhoEventos);
                await Auditar.Registrar(db, ctx, "Configurou envio de eventos",
                    $"{d.Nome} -> {ipServidor}:{ctx.Connection.LocalPort} (destino {r.Slot}, {r.Acao})");
                return Results.Ok(new { ipServidor, porta = ctx.Connection.LocalPort, r.Slot, r.Acao, r.TesteOk, r.Outros });
            }
            catch (HikException e) { return Erro(e.Message); }
        });

        adm.MapPost("/{id:int}/importar-eventos", async (int id, int? horas, AppDb db, Equipamentos eq) =>
        {
            var d = await db.Dispositivos.FindAsync(id);
            if (d == null) return Results.NotFound();
            try
            {
                using var hik = eq.Cliente(d, TimeSpan.FromSeconds(20));
                try { await MedirRelogio(hik, d); } catch (HikException) { }
                var fim = DateTime.Now;
                var itens = await hik.BuscarEventosAsync(fim.AddHours(-(horas ?? 24)), fim);
                var novos = 0;
                var ignorados = 0;
                foreach (var i in itens)
                {
                    var ev = TraducaoEventos.DeHistorico(i);
                    if (!TraducaoEventos.Aceita(d, ev.Categoria)) { ignorados++; continue; }
                    if (ev.SerialNo != null && await db.Eventos.AnyAsync(e => e.DispositivoId == id && e.SerialNo == ev.SerialNo))
                        continue;
                    ev.DispositivoId = d.Id;
                    ev.DispositivoNome = d.Nome;
                    ev.RecebidoEm = DateTime.Now;
                    TraducaoEventos.CorrigirHorario(ev, d);
                    db.Eventos.Add(ev);
                    novos++;
                }
                d.UltimoContato = DateTime.Now;
                await db.SaveChangesAsync();
                return Results.Ok(new { encontrados = itens.Count, novos, ignorados });
            }
            catch (HikException e) { return Erro(e.Message); }
        });
    }

    /// <summary>Mede a diferença entre o relógio do equipamento e o do servidor.</summary>
    public static async Task MedirRelogio(HikClient hik, Dispositivo d)
    {
        var antes = DateTimeOffset.Now;
        var rel = await hik.LerRelogioAsync();
        var meio = antes + (DateTimeOffset.Now - antes) / 2;   // desconta o tempo da chamada
        d.RelogioDiferencaSeg = (int)Math.Round((rel - meio).TotalSeconds);
        d.RelogioMedidoEm = DateTime.Now;
    }

    /// <summary>Descobre qual IP desta máquina é usado para falar com o equipamento.</summary>
    private static string? IpLocalPara(string ipDispositivo)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(IPAddress.Parse(ipDispositivo), 80);
            return (s.LocalEndPoint as IPEndPoint)?.Address.ToString();
        }
        catch { return null; }
    }

    // ================================================================= regras

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d$")]
    private static partial Regex Hora();

    private static string? ValidarHorarios(Dictionary<string, List<string[]>>? h)
    {
        if (h == null) return "Informe os horários.";
        foreach (var dia in h.Keys)
        {
            if (!Regra.Dias.Contains(dia)) return $"Dia inválido: {dia}";
            var faixas = h[dia].OrderBy(f => f.ElementAtOrDefault(0)).ToList();
            if (faixas.Count > 8) return $"{dia}: máximo de 8 faixas por dia.";
            for (var i = 0; i < faixas.Count; i++)
            {
                var f = faixas[i];
                if (f.Length != 2 || !Hora().IsMatch(f[0]) || !Hora().IsMatch(f[1])) return $"{dia}: horário inválido.";
                if (string.CompareOrdinal(f[0], f[1]) >= 0) return $"{dia}: início {f[0]} precisa ser antes do fim {f[1]}.";
                if (i > 0 && string.CompareOrdinal(f[0], faixas[i - 1][1]) < 0) return $"{dia}: faixas se sobrepõem.";
            }
            h[dia] = faixas;
        }
        return null;
    }

    private static object Dto(Regra r, int pessoas) => new
    {
        r.Id, r.Nome, r.NumeroEquipamento, horarios = r.LerHorarios(), pessoas
    };

    private static void MapearRegras(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/regras");
        var adm = g.MapGroup("").RequireAuthorization(Politicas.Admin);

        g.MapGet("/", async (AppDb db) =>
        {
            var regras = await db.Regras.OrderBy(r => r.Nome).ToListAsync();
            var contagem = await db.Pessoas.Where(p => p.RegraId != null)
                .GroupBy(p => p.RegraId).Select(x => new { x.Key, Qtd = x.Count() }).ToListAsync();
            return Results.Ok(regras.Select(r => Dto(r, contagem.FirstOrDefault(c => c.Key == r.Id)?.Qtd ?? 0)));
        });

        async Task<IResult> Salvar(Regra? r, RegraReq req, AppDb db, HttpContext ctx)
        {
            if (string.IsNullOrWhiteSpace(req.Nome)) return Erro("Dê um nome para a regra.");
            if (req.NumeroEquipamento < 2 || req.NumeroEquipamento > 32)
                return Erro("O número no equipamento deve ser de 2 a 32 (o 1 é o 24h padrão).");
            var erro = ValidarHorarios(req.Horarios);
            if (erro != null) return Erro(erro);
            if (await db.Regras.AnyAsync(x => x.NumeroEquipamento == req.NumeroEquipamento && (r == null || x.Id != r.Id)))
                return Erro($"O número {req.NumeroEquipamento} já é usado por outra regra.");

            var numeroAntigo = r?.NumeroEquipamento;
            r ??= db.Regras.Add(new Regra()).Entity;
            r.Nome = req.Nome.Trim();
            r.NumeroEquipamento = req.NumeroEquipamento;
            r.HorariosJson = JsonSerializer.Serialize(req.Horarios);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, numeroAntigo == null ? "Regra criada" : "Regra alterada",
                $"{r.Nome} (nº {r.NumeroEquipamento}): " + string.Join(" | ", req.Horarios
                    .Where(h => h.Value.Count > 0).Select(h => $"{h.Key[..3]} {string.Join(",", h.Value.Select(f => f[0] + "-" + f[1]))}")));

            await Fila.Enfileirar(db, TipoJob.Regra, r.NumeroEquipamento.ToString());
            if (numeroAntigo.HasValue && numeroAntigo != r.NumeroEquipamento)
            {
                await Fila.Enfileirar(db, TipoJob.Regra, numeroAntigo.Value.ToString());   // desativa o antigo
                foreach (var e in await db.Pessoas.Where(p => p.RegraId == r.Id).Select(p => p.EmployeeNo).ToListAsync())
                    await Fila.Enfileirar(db, TipoJob.Pessoa, e);
            }
            return Results.Ok(Dto(r, 0));
        }

        adm.MapPost("/", (RegraReq req, AppDb db, HttpContext ctx) => Salvar(null, req, db, ctx));

        adm.MapPut("/{id:int}", async (int id, RegraReq req, AppDb db, HttpContext ctx) =>
        {
            var r = await db.Regras.FindAsync(id);
            return r == null ? Results.NotFound() : await Salvar(r, req, db, ctx);
        });

        adm.MapDelete("/{id:int}", async (int id, AppDb db, HttpContext ctx) =>
        {
            var r = await db.Regras.FindAsync(id);
            if (r == null) return Results.NotFound();
            var qtd = await db.Pessoas.CountAsync(p => p.RegraId == id);
            if (qtd > 0) return Erro($"{qtd} pessoa(s) usam esta regra. Troque a regra delas antes de excluir.", 409);
            var numero = r.NumeroEquipamento;
            db.Regras.Remove(r);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Regra excluída", $"{r.Nome} (nº {numero})");
            await Fila.Enfileirar(db, TipoJob.Regra, numero.ToString());
            return Results.Ok();
        });
    }

    // ================================================================= pessoas

    private static object Dto(Pessoa p) => new
    {
        p.Id, p.EmployeeNo, p.Nome, p.Documento, p.Unidade, p.Tipo, p.RegraId,
        regra = p.Regra?.Nome, p.ValidoDe, p.ValidoAte, p.Ativo, temFoto = p.FotoArquivo != null,
        p.CriadoEm, p.AtualizadoEm,
        p.TodosDispositivos,
        dispositivos = p.Dispositivos.Select(d => d.DispositivoId),
        cartoes = p.Cartoes.OrderBy(c => c.Id).Select(c => new { c.Numero, c.Descricao }),
        veiculos = p.Veiculos.OrderBy(v => v.Id).Select(v => new { v.Placa, v.Marca, v.Modelo, v.Cor, v.Tag })
    };

    [GeneratedRegex(@"^[0-9A-Za-z]{1,32}$")]
    private static partial Regex NumeroCartaoValido();

    [GeneratedRegex(@"^[A-Z]{3}[0-9][A-Z0-9][0-9]{2}$")]
    private static partial Regex PlacaValida();

    private static string NormalizarPlaca(string? p) =>
        new string((p ?? "").ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string? Limpo(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex EmployeeNoValido();

    private static void MapearPessoas(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/pessoas");
        var opr = g.MapGroup("").RequireAuthorization(Politicas.Operador);

        g.MapGet("/", async (string? busca, AppDb db) =>
        {
            var q = db.Pessoas.Include(p => p.Regra).Include(p => p.Cartoes).Include(p => p.Veiculos)
                .Include(p => p.Dispositivos).AsQueryable();
            if (!string.IsNullOrWhiteSpace(busca))
            {
                var b = busca.Trim();
                var placa = NormalizarPlaca(b);
                q = q.Where(p => p.Nome.Contains(b) || p.EmployeeNo.Contains(b) ||
                                 (p.Unidade != null && p.Unidade.Contains(b)) ||
                                 (p.Documento != null && p.Documento.Contains(b)) ||
                                 p.Cartoes.Any(c => c.Numero.Contains(b)) ||
                                 p.Veiculos.Any(v => (placa != "" && v.Placa.Contains(placa)) || (v.Tag != null && v.Tag.Contains(b))));
            }
            return Results.Ok((await q.OrderBy(p => p.Nome).Take(1000).ToListAsync()).Select(Dto));
        });

        g.MapGet("/{id:int}", async (int id, AppDb db) =>
        {
            var p = await db.Pessoas.Include(x => x.Regra).Include(x => x.Cartoes).Include(x => x.Veiculos)
                .Include(x => x.Dispositivos).FirstOrDefaultAsync(x => x.Id == id);
            return p == null ? Results.NotFound() : Results.Ok(Dto(p));
        });

        async Task<IResult> Salvar(Pessoa? p, PessoaReq req, AppDb db, HttpContext ctx)
        {
            if (string.IsNullOrWhiteSpace(req.Nome)) return Erro("Informe o nome.");
            var emp = req.EmployeeNo?.Trim();
            if (!string.IsNullOrEmpty(emp) && !EmployeeNoValido().IsMatch(emp))
                return Erro("ID no equipamento: use só letras, números, - ou _ (até 32).");
            if (!string.IsNullOrEmpty(emp) && await db.Pessoas.AnyAsync(x => x.EmployeeNo == emp && (p == null || x.Id != p.Id)))
                return Erro($"O ID {emp} já é usado por outra pessoa.");
            if (req.RegraId.HasValue && await db.Regras.FindAsync(req.RegraId.Value) == null)
                return Erro("Regra não encontrada.");
            if (req.ValidoDe.HasValue && req.ValidoAte.HasValue && req.ValidoDe >= req.ValidoAte)
                return Erro("A data de início da validade precisa ser antes do fim.");

            // ---- cartões e veículos (null = não mexer)
            var pid = p?.Id ?? 0;
            List<Cartao>? novosCartoes = null;
            List<Veiculo>? novosVeiculos = null;
            if (req.Cartoes != null)
            {
                novosCartoes = new();
                foreach (var c in req.Cartoes)
                {
                    var n = (c.Numero ?? "").Trim();
                    if (!NumeroCartaoValido().IsMatch(n)) return Erro($"Número de cartão inválido: \"{n}\" (só letras e números, até 32).");
                    if (novosCartoes.Any(x => x.Numero == n)) return Erro($"Cartão {n} repetido.");
                    novosCartoes.Add(new Cartao { Numero = n, Descricao = Limpo(c.Descricao) });
                }
            }
            if (req.Veiculos != null)
            {
                novosVeiculos = new();
                foreach (var v in req.Veiculos)
                {
                    var placa = NormalizarPlaca(v.Placa);
                    if (!PlacaValida().IsMatch(placa)) return Erro($"Placa inválida: \"{v.Placa}\" (ex.: ABC1234 ou ABC1D23).");
                    if (novosVeiculos.Any(x => x.Placa == placa)) return Erro($"Placa {placa} repetida.");
                    var tag = Limpo(v.Tag);
                    if (tag != null && !NumeroCartaoValido().IsMatch(tag)) return Erro($"TAG inválida no veículo {placa} (só letras e números, até 32).");
                    if (tag != null && novosVeiculos.Any(x => x.Tag == tag)) return Erro($"TAG {tag} repetida.");
                    novosVeiculos.Add(new Veiculo { Placa = placa, Marca = Limpo(v.Marca), Modelo = Limpo(v.Modelo), Cor = Limpo(v.Cor), Tag = tag });
                }
            }
            // O mesmo número não pode ser cartão e TAG ao mesmo tempo (no equipamento os dois são "cartão")
            var credenciais = (novosCartoes?.Select(c => c.Numero) ?? Enumerable.Empty<string>())
                .Concat(novosVeiculos?.Where(v => v.Tag != null).Select(v => v.Tag!) ?? Enumerable.Empty<string>()).ToList();
            var dup = credenciais.GroupBy(x => x).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) return Erro($"O número {dup.Key} está como cartão e como TAG. Use números diferentes.");
            if (credenciais.Count > 0)
            {
                var cartaoOutro = await db.Cartoes.Include(c => c.Pessoa)
                    .FirstOrDefaultAsync(c => c.PessoaId != pid && credenciais.Contains(c.Numero));
                if (cartaoOutro != null) return Erro($"O número {cartaoOutro.Numero} já é cartão de {cartaoOutro.Pessoa?.Nome}.");
                var tagOutro = await db.Veiculos.Include(v => v.Pessoa)
                    .FirstOrDefaultAsync(v => v.PessoaId != pid && v.Tag != null && credenciais.Contains(v.Tag));
                if (tagOutro != null) return Erro($"O número {tagOutro.Tag} já é TAG do veículo {tagOutro.Placa} de {tagOutro.Pessoa?.Nome}.");
            }
            if (novosVeiculos is { Count: > 0 })
            {
                var placas = novosVeiculos.Select(v => v.Placa).ToList();
                var placaOutro = await db.Veiculos.Include(v => v.Pessoa)
                    .FirstOrDefaultAsync(v => v.PessoaId != pid && placas.Contains(v.Placa));
                if (placaOutro != null) return Erro($"A placa {placaOutro.Placa} já está cadastrada para {placaOutro.Pessoa?.Nome}.");
            }

            // ---- dispositivos com acesso
            List<int>? dispsEscolhidos = null;
            if (req.TodosDispositivos == false)
            {
                dispsEscolhidos = (req.Dispositivos ?? new()).Distinct().ToList();
                if (dispsEscolhidos.Count == 0)
                    return Erro("Escolha pelo menos um dispositivo (ou marque \"Todos os dispositivos\"). Para bloquear em todos, desmarque \"Ativo\".");
                var existentes = await db.Dispositivos.Where(d => dispsEscolhidos.Contains(d.Id)).Select(d => d.Id).ToListAsync();
                if (existentes.Count != dispsEscolhidos.Count) return Erro("Dispositivo não encontrado. Recarregue a página.");
            }

            var empAntigo = p?.EmployeeNo;
            var nova = p == null;
            p ??= db.Pessoas.Add(new Pessoa { EmployeeNo = "tmp-" + Guid.NewGuid().ToString("N")[..10] }).Entity;
            p.Nome = req.Nome.Trim();
            p.Documento = req.Documento?.Trim();
            p.Unidade = req.Unidade?.Trim();
            p.Tipo = string.IsNullOrWhiteSpace(req.Tipo) ? "morador" : req.Tipo.Trim();
            p.RegraId = req.RegraId;
            p.ValidoDe = req.ValidoDe;
            p.ValidoAte = req.ValidoAte;
            p.Ativo = req.Ativo;
            p.AtualizadoEm = DateTime.Now;
            if (!string.IsNullOrEmpty(emp)) p.EmployeeNo = emp;
            await db.SaveChangesAsync();

            if (p.EmployeeNo.StartsWith("tmp-"))
                p.EmployeeNo = (100000 + p.Id).ToString();

            var extras = new List<string>();
            if (req.TodosDispositivos.HasValue)
            {
                var antes = await db.PessoaDispositivos.Where(x => x.PessoaId == p.Id).ToListAsync();
                var idsAntes = p.TodosDispositivos ? "todos" : string.Join(",", antes.Select(x => x.DispositivoId).OrderBy(x => x));
                foreach (var x in antes) db.Remove(x);
                p.TodosDispositivos = req.TodosDispositivos.Value;
                if (dispsEscolhidos != null)
                    foreach (var id in dispsEscolhidos) db.PessoaDispositivos.Add(new PessoaDispositivo { PessoaId = p.Id, DispositivoId = id });
                var idsDepois = p.TodosDispositivos ? "todos" : string.Join(",", dispsEscolhidos!.OrderBy(x => x));
                if (idsAntes != idsDepois)
                {
                    var nomes = p.TodosDispositivos ? "todos"
                        : string.Join(", ", await db.Dispositivos.Where(d => dispsEscolhidos!.Contains(d.Id)).Select(d => d.Nome).ToListAsync());
                    extras.Add($"acesso: {nomes}");
                }
            }
            if (novosCartoes != null)
            {
                var antes = await db.Cartoes.Where(c => c.PessoaId == p.Id).ToListAsync();
                var listaAntes = string.Join(",", antes.Select(c => c.Numero).OrderBy(x => x));
                foreach (var c in antes) db.Remove(c);
                foreach (var c in novosCartoes) { c.PessoaId = p.Id; db.Cartoes.Add(c); }
                var listaDepois = string.Join(",", novosCartoes.Select(c => c.Numero).OrderBy(x => x));
                if (listaAntes != listaDepois) extras.Add($"cartões: {(listaDepois == "" ? "nenhum" : listaDepois)}");
            }
            if (novosVeiculos != null)
            {
                var antes = await db.Veiculos.Where(v => v.PessoaId == p.Id).ToListAsync();
                var listaAntes = string.Join(",", antes.Select(v => $"{v.Placa}/{v.Tag}").OrderBy(x => x));
                foreach (var v in antes) db.Remove(v);
                foreach (var v in novosVeiculos) { v.PessoaId = p.Id; db.Veiculos.Add(v); }
                var listaDepois = string.Join(",", novosVeiculos.Select(v => $"{v.Placa}/{v.Tag}").OrderBy(x => x));
                if (listaAntes != listaDepois)
                    extras.Add($"veículos: {(novosVeiculos.Count == 0 ? "nenhum" : string.Join(", ", novosVeiculos.Select(v => v.Placa + (v.Tag != null ? $" (TAG {v.Tag})" : ""))))}");
            }
            await db.SaveChangesAsync();

            await Auditar.Registrar(db, ctx, nova ? "Pessoa cadastrada" : "Pessoa alterada",
                $"{p.Nome} (ID {p.EmployeeNo}){(p.Ativo ? "" : ", INATIVA")}{(empAntigo != null && empAntigo != p.EmployeeNo ? $", ID antigo {empAntigo}" : "")}" +
                (extras.Count > 0 ? "; " + string.Join("; ", extras) : ""));
            await Fila.Enfileirar(db, TipoJob.Pessoa, p.EmployeeNo);
            if (!nova && empAntigo != null && empAntigo != p.EmployeeNo)
                await Fila.Enfileirar(db, TipoJob.Pessoa, empAntigo);   // remove o ID antigo dos equipamentos
            return Results.Ok(new { p.Id, p.EmployeeNo });
        }

        opr.MapPost("/", (PessoaReq req, AppDb db, HttpContext ctx) => Salvar(null, req, db, ctx));

        opr.MapPut("/{id:int}", async (int id, PessoaReq req, AppDb db, HttpContext ctx) =>
        {
            var p = await db.Pessoas.FindAsync(id);
            return p == null ? Results.NotFound() : await Salvar(p, req, db, ctx);
        });

        opr.MapDelete("/{id:int}", async (int id, AppDb db, Pastas pastas, HttpContext ctx) =>
        {
            var p = await db.Pessoas.FindAsync(id);
            if (p == null) return Results.NotFound();
            if (p.FotoArquivo != null) File.Delete(Path.Combine(pastas.Fotos, p.FotoArquivo));
            var emp = p.EmployeeNo;
            db.Pessoas.Remove(p);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Pessoa excluída", $"{p.Nome} (ID {emp})");
            await Fila.Enfileirar(db, TipoJob.Pessoa, emp);
            return Results.Ok();
        });

        opr.MapPost("/{id:int}/foto", async (int id, HttpRequest http, AppDb db, Pastas pastas, HttpContext ctx) =>
        {
            var p = await db.Pessoas.FindAsync(id);
            if (p == null) return Results.NotFound();
            if (!http.HasFormContentType) return Erro("Envie a foto como multipart/form-data.");
            var form = await http.ReadFormAsync();
            var arq = form.Files.GetFile("foto");
            if (arq == null || arq.Length == 0) return Erro("Nenhuma foto enviada.");
            if (arq.Length > 300 * 1024) return Erro("Foto muito grande (máx. 300 KB). O painel já reduz automaticamente.");
            using var ms = new MemoryStream();
            await arq.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8) return Erro("A foto precisa ser JPEG.");

            var nome = $"{p.Id}_{DateTime.Now:yyyyMMddHHmmss}.jpg";
            await File.WriteAllBytesAsync(Path.Combine(pastas.Fotos, nome), bytes);
            if (p.FotoArquivo != null) File.Delete(Path.Combine(pastas.Fotos, p.FotoArquivo));
            p.FotoArquivo = nome;
            p.AtualizadoEm = DateTime.Now;
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Foto alterada", $"{p.Nome} (ID {p.EmployeeNo})");
            await Fila.Enfileirar(db, TipoJob.Pessoa, p.EmployeeNo);
            return Results.Ok();
        });

        g.MapGet("/{id:int}/foto", async (int id, AppDb db, Pastas pastas) =>
        {
            var p = await db.Pessoas.FindAsync(id);
            if (p?.FotoArquivo == null) return Results.NotFound();
            var caminho = Path.Combine(pastas.Fotos, p.FotoArquivo);
            return File.Exists(caminho) ? Results.File(caminho, "image/jpeg") : Results.NotFound();
        });

        g.MapGet("/{id:int}/sync", async (int id, AppDb db) =>
        {
            var p = await db.Pessoas.FindAsync(id);
            if (p == null) return Results.NotFound();
            var nomes = await db.Dispositivos.ToDictionaryAsync(d => d.Id, d => d.Nome);
            var jobs = await db.Fila.Where(j => j.Tipo == TipoJob.Pessoa && j.Referencia == p.EmployeeNo)
                .OrderByDescending(j => j.Id).Take(20).ToListAsync();
            return Results.Ok(jobs.GroupBy(j => j.DispositivoId).Select(x => x.First()).Select(j => new
            {
                dispositivo = nomes.GetValueOrDefault(j.DispositivoId, "?"), j.Status, j.UltimoErro, j.ConcluidoEm
            }));
        });
    }

    // ================================================================= eventos

    private static void MapearEventos(WebApplication app, RouteGroupBuilder api)
    {
        // Recebe eventos em tempo real dos equipamentos (sem login: o equipamento não autentica).
        // Só aceita de IPs cadastrados como dispositivo.
        app.MapPost(CaminhoEventos, async (HttpContext ctx, AppDb db, Pastas pastas) =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip?.IsIPv4MappedToIPv6 == true) ip = ip.MapToIPv4();
            var ipTxt = ip?.ToString() ?? "";
            var disp = await db.Dispositivos.FirstOrDefaultAsync(d => d.Ip == ipTxt);
            if (disp == null)
            {
                IpsDesconhecidos.AddOrUpdate(ipTxt, (DateTime.Now, 1), (_, v) => (DateTime.Now, v.Qtd + 1));
                ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Eventos")
                    .LogWarning("Evento recebido de {Ip}, que não está cadastrado como dispositivo: descartado.", ipTxt);
                return Results.StatusCode(403);
            }
            disp.UltimoEventoRecebido = DateTime.Now;

            var jsons = new List<string>();
            IFormFile? imagem = null;
            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync();
                // O facial manda junto a foto capturada no momento (se "enviar imagem" estiver ativo nele)
                imagem = form.Files.FirstOrDefault(f => f.ContentType.StartsWith("image/") && f.Length > 0 && f.Length < 2_000_000);
                foreach (var campo in form)
                    foreach (var valor in campo.Value)
                        if (valor != null && valor.TrimStart().StartsWith('{')) jsons.Add(valor);
                foreach (var f in form.Files.Where(f => f.ContentType.Contains("json")))
                {
                    using var r = new StreamReader(f.OpenReadStream());
                    jsons.Add(await r.ReadToEndAsync());
                }
            }
            else
            {
                using var r = new StreamReader(ctx.Request.Body);
                jsons.Add(await r.ReadToEndAsync());
            }

            disp.UltimoContato = DateTime.Now;
            foreach (var txt in jsons)
            {
                JsonNode? raiz;
                try { raiz = JsonNode.Parse(txt); }
                catch (JsonException) { GuardarBruto(disp.Id, txt, "ignorado: não é JSON válido"); continue; }
                if (raiz == null) continue;
                var ev = TraducaoEventos.DePush(raiz);
                if (ev == null)
                {
                    var tipoEv = raiz["eventType"]?.ToString() ?? "?";
                    GuardarBruto(disp.Id, txt, tipoEv == "heartBeat" ? "heartbeat (sinal de vida, ok)" : $"ignorado: tipo \"{tipoEv}\" não é evento de acesso");
                    continue;
                }
                if (!TraducaoEventos.Aceita(disp, ev.Categoria))
                {
                    GuardarBruto(disp.Id, txt, $"filtrado: \"{ev.Descricao}\" é do tipo \"{ev.Categoria}\", que está desmarcado neste dispositivo");
                    continue;
                }
                if (ev.SerialNo != null && await db.Eventos.AnyAsync(e => e.DispositivoId == disp.Id && e.SerialNo == ev.SerialNo))
                {
                    GuardarBruto(disp.Id, txt, "duplicado: já registrado");
                    continue;
                }
                ev.RecebidoEm = DateTime.Now;
                TraducaoEventos.CorrigirHorario(ev, disp);
                GuardarBruto(disp.Id, txt, $"registrado: {ev.Descricao}");
                ev.DispositivoId = disp.Id;
                ev.DispositivoNome = disp.Nome;
                if (imagem != null)
                {
                    var nome = $"{DateTime.Now:yyyyMMdd_HHmmss}_{disp.Id}_{Guid.NewGuid().ToString("N")[..8]}.jpg";
                    await using (var fs = File.Create(Path.Combine(pastas.Capturas, nome)))
                        await imagem.CopyToAsync(fs);
                    ev.CapturaArquivo = nome;
                    imagem = null;   // uma imagem por evento
                }
                db.Eventos.Add(ev);
            }
            await db.SaveChangesAsync();
            return Results.Ok();
        }).AllowAnonymous().DisableAntiforgery();

        api.MapGet("/eventos/{id:long}/captura", async (long id, AppDb db, Pastas pastas) =>
        {
            var e = await db.Eventos.FindAsync(id);
            if (e?.CapturaArquivo == null) return Results.NotFound();
            var caminho = Path.Combine(pastas.Capturas, e.CapturaArquivo);
            return File.Exists(caminho) ? Results.File(caminho, "image/jpeg") : Results.NotFound();
        });

        // Monitor: com desdeId traz só os eventos novos (para a tela ir acrescentando).
        api.MapGet("/monitor", async (long? desdeId, int? dispositivoId, AppDb db, Pastas pastas) =>
        {
            var q = db.Eventos.AsQueryable();
            if (dispositivoId.HasValue) q = q.Where(e => e.DispositivoId == dispositivoId);
            var lista = desdeId.HasValue
                ? await q.Where(e => e.Id > desdeId).OrderBy(e => e.Id).Take(100).ToListAsync()
                : (await q.OrderByDescending(e => e.Id).Take(40).ToListAsync()).OrderBy(e => e.Id).ToList();

            var emps = lista.Where(e => e.EmployeeNo != null).Select(e => e.EmployeeNo!).Distinct().ToList();
            var numsCartao = lista.Where(e => e.CartaoNo != null).Select(e => e.CartaoNo!).Distinct().ToList();
            var veiculosPorTag = numsCartao.Count == 0 ? new List<Veiculo>()
                : await db.Veiculos.Where(v => v.Tag != null && numsCartao.Contains(v.Tag)).ToListAsync();
            var pessoas = await db.Pessoas.Include(p => p.Regra).Include(p => p.Veiculos)
                .Where(p => emps.Contains(p.EmployeeNo)).ToListAsync();

            var hoje = DateTime.Today;
            var qh = db.Eventos.Where(e => e.DataHora >= hoje);
            if (dispositivoId.HasValue) qh = qh.Where(e => e.DispositivoId == dispositivoId);

            return Results.Ok(new
            {
                eventos = lista.Select(e =>
                {
                    var p = e.EmployeeNo == null ? null : pessoas.FirstOrDefault(x => x.EmployeeNo == e.EmployeeNo);
                    var veicTag = e.CartaoNo == null ? null : veiculosPorTag.FirstOrDefault(v => v.Tag == e.CartaoNo);
                    return new
                    {
                        e.Id, e.DataHora, e.Categoria, e.Descricao, e.Liberado, e.DispositivoNome, e.EmployeeNo, e.CartaoNo,
                        tagVeiculo = veicTag == null ? null
                            : string.Join(" ", new[] { veicTag.Placa, veicTag.Marca, veicTag.Modelo, veicTag.Cor }.Where(x => !string.IsNullOrEmpty(x))),
                        nome = p?.Nome ?? e.NomePessoa,
                        pessoaId = p?.Id,
                        temFoto = p?.FotoArquivo != null,
                        unidade = p?.Unidade,
                        tipoPessoa = p?.Tipo,
                        regra = p?.Regra?.Nome,
                        validoAte = p?.ValidoAte,
                        veiculos = p?.Veiculos.Select(v => string.Join(" ", new[] { v.Placa, v.Marca, v.Modelo, v.Cor }.Where(x => !string.IsNullOrEmpty(x)))),
                        temCaptura = e.CapturaArquivo != null && File.Exists(Path.Combine(pastas.Capturas, e.CapturaArquivo))
                    };
                }),
                resumo = new
                {
                    liberados = await qh.CountAsync(e => e.Liberado == true),
                    negados = await qh.CountAsync(e => e.Liberado == false),
                    alertas = await qh.CountAsync(e => e.Categoria == "porta_tempo" || e.Categoria == "porta_forcada")
                }
            });
        });

        api.MapGet("/eventos/tipos", () =>
            Results.Ok(TraducaoEventos.Tipos.Select(t => new { chave = t.Chave, nome = t.Nome })));

        api.MapGet("/eventos", async (string? busca, int? dispositivoId, bool? negados, string? tipo, int? limite, AppDb db) =>
        {
            var q = db.Eventos.AsQueryable();
            if (dispositivoId.HasValue) q = q.Where(e => e.DispositivoId == dispositivoId);
            if (negados == true) q = q.Where(e => e.Liberado == false);
            if (!string.IsNullOrWhiteSpace(tipo)) q = q.Where(e => e.Categoria == tipo);
            if (!string.IsNullOrWhiteSpace(busca))
            {
                var b = busca.Trim();
                q = q.Where(e => (e.NomePessoa != null && e.NomePessoa.Contains(b)) ||
                                 (e.EmployeeNo != null && e.EmployeeNo.Contains(b)) ||
                                 (e.CartaoNo != null && e.CartaoNo.Contains(b)));
            }
            var lista = await q.OrderByDescending(e => e.DataHora).ThenByDescending(e => e.Id)
                .Take(Math.Clamp(limite ?? 200, 1, 2000)).ToListAsync();
            return Results.Ok(lista);
        });
    }

    // ================================================================= fila

    private static void MapearFila(RouteGroupBuilder api)
    {
        var opr = api.MapGroup("/fila").RequireAuthorization(Politicas.Operador);
        opr.MapGet("/", async (AppDb db) =>
        {
            var nomes = await db.Dispositivos.ToDictionaryAsync(d => d.Id, d => d.Nome);
            var jobs = await db.Fila.Where(j => j.Status != StatusJob.Ok)
                .OrderBy(j => j.Id).Take(500).ToListAsync();
            var recentes = await db.Fila.Where(j => j.Status == StatusJob.Ok)
                .OrderByDescending(j => j.ConcluidoEm).Take(50).ToListAsync();
            object Map(SyncJob j) => new
            {
                j.Id, dispositivo = nomes.GetValueOrDefault(j.DispositivoId, "?"), j.Tipo, j.Referencia, j.Status,
                j.Tentativas, j.ProximaTentativa, j.UltimoErro, j.CriadoEm, j.ConcluidoEm
            };
            return Results.Ok(new { pendentes = jobs.Select(Map), recentes = recentes.Select(Map) });
        });

        opr.MapPost("/{id:long}/reprocessar", async (long id, AppDb db) =>
        {
            var j = await db.Fila.FindAsync(id);
            if (j == null) return Results.NotFound();
            j.Status = StatusJob.Pendente;
            j.Tentativas = 0;
            j.ProximaTentativa = DateTime.Now;
            await db.SaveChangesAsync();
            return Results.Ok();
        });

        opr.MapPost("/reprocessar-erros", async (AppDb db) =>
        {
            var n = await db.Fila.Where(j => j.Status == StatusJob.Erro)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, StatusJob.Pendente)
                    .SetProperty(j => j.Tentativas, 0)
                    .SetProperty(j => j.ProximaTentativa, DateTime.Now));
            return Results.Ok(new { reprocessados = n });
        });
    }

    // ================================================================= operadores

    private static object Dto(Operador o) => new
    {
        o.Id, usuario = o.Login, o.Nome, o.Perfil, o.Ativo, o.TrocarSenha, o.CriadoEm, o.UltimoAcesso
    };

    [GeneratedRegex(@"^[a-z0-9._-]{3,40}$")]
    private static partial Regex LoginValido();

    private static void MapearOperadores(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/operadores").RequireAuthorization(Politicas.Admin);

        g.MapGet("/", async (AppDb db) =>
            Results.Ok((await db.Operadores.OrderBy(o => o.Nome).ToListAsync()).Select(Dto)));

        g.MapPost("/", async (OperadorReq req, AppDb db, HttpContext ctx) =>
        {
            var login = (req.Login ?? "").Trim().ToLowerInvariant();
            if (!LoginValido().IsMatch(login)) return Erro("Login: 3 a 40 caracteres, só letras minúsculas, números, ponto, - ou _.");
            if (string.IsNullOrWhiteSpace(req.Nome)) return Erro("Informe o nome.");
            if (!Perfis.Todos.Contains(req.Perfil)) return Erro("Perfil inválido.");
            var erro = Senhas.Validar(req.Senha);
            if (erro != null) return Erro(erro);
            if (await db.Operadores.AnyAsync(o => o.Login == login)) return Erro("Já existe um operador com esse login.");
            var op = new Operador
            {
                Login = login, Nome = req.Nome.Trim(), Perfil = req.Perfil, Ativo = req.Ativo,
                SenhaHash = Senhas.Hash(req.Senha!), TrocarSenha = true
            };
            db.Operadores.Add(op);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Operador criado", $"{op.Login} ({op.Perfil})");
            return Results.Ok(Dto(op));
        });

        g.MapPut("/{id:int}", async (int id, OperadorReq req, AppDb db, HttpContext ctx) =>
        {
            var op = await db.Operadores.FindAsync(id);
            if (op == null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(req.Nome)) return Erro("Informe o nome.");
            if (!Perfis.Todos.Contains(req.Perfil)) return Erro("Perfil inválido.");
            var euMesmo = op.Id == Auditar.IdOperador(ctx.User);
            if (euMesmo && (!req.Ativo || req.Perfil != Perfis.Admin))
                return Erro("Você não pode desativar nem tirar o perfil de administrador de você mesmo.");
            if (op.Perfil == Perfis.Admin && (req.Perfil != Perfis.Admin || !req.Ativo) &&
                await db.Operadores.CountAsync(o => o.Perfil == Perfis.Admin && o.Ativo && o.Id != op.Id) == 0)
                return Erro("Precisa existir pelo menos um administrador ativo.");

            var mudancas = new List<string>();
            if (op.Perfil != req.Perfil) mudancas.Add($"perfil {op.Perfil} -> {req.Perfil}");
            if (op.Ativo != req.Ativo) mudancas.Add(req.Ativo ? "reativado" : "desativado");
            if (!string.IsNullOrEmpty(req.Senha))
            {
                var erro = Senhas.Validar(req.Senha);
                if (erro != null) return Erro(erro);
                op.SenhaHash = Senhas.Hash(req.Senha);
                op.TrocarSenha = !euMesmo;
                mudancas.Add("senha redefinida");
            }
            var derrubaSessao = op.Perfil != req.Perfil || op.Ativo != req.Ativo || !string.IsNullOrEmpty(req.Senha);
            op.Nome = req.Nome.Trim();
            op.Perfil = req.Perfil;
            op.Ativo = req.Ativo;
            if (derrubaSessao) op.Carimbo = Guid.NewGuid().ToString("N");
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Operador alterado", $"{op.Login}{(mudancas.Count > 0 ? ": " + string.Join(", ", mudancas) : "")}");
            if (euMesmo && derrubaSessao) await Entrar(ctx, op);
            return Results.Ok(Dto(op));
        });

        g.MapDelete("/{id:int}", async (int id, AppDb db, HttpContext ctx) =>
        {
            var op = await db.Operadores.FindAsync(id);
            if (op == null) return Results.NotFound();
            if (op.Id == Auditar.IdOperador(ctx.User)) return Erro("Você não pode excluir você mesmo.");
            if (op.Perfil == Perfis.Admin && op.Ativo &&
                await db.Operadores.CountAsync(o => o.Perfil == Perfis.Admin && o.Ativo && o.Id != op.Id) == 0)
                return Erro("Precisa existir pelo menos um administrador ativo.");
            db.Operadores.Remove(op);
            await db.SaveChangesAsync();
            await Auditar.Registrar(db, ctx, "Operador excluído", op.Login);
            return Results.Ok();
        });
    }

    // ================================================================= auditoria

    private static void MapearAuditoria(RouteGroupBuilder api)
    {
        api.MapGet("/auditoria", async (string? busca, int? limite, AppDb db) =>
        {
            var q = db.Auditoria.AsQueryable();
            if (!string.IsNullOrWhiteSpace(busca))
            {
                var b = busca.Trim();
                q = q.Where(a => a.Operador.Contains(b) || a.Acao.Contains(b) || (a.Detalhe != null && a.Detalhe.Contains(b)));
            }
            return Results.Ok(await q.OrderByDescending(a => a.Id).Take(Math.Clamp(limite ?? 300, 1, 5000)).ToListAsync());
        }).RequireAuthorization(Politicas.Admin);
    }
}
