using ControleAcesso.Data;
using ControleAcesso.Hikvision;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace ControleAcesso.Sync;

/// <summary>Caminhos de arquivos do sistema (banco, fotos, chaves).</summary>
public class Pastas
{
    public string Base { get; }
    public string Fotos => Path.Combine(Base, "fotos");
    public string Capturas => Path.Combine(Base, "capturas");

    public Pastas(string baseDir)
    {
        Base = baseDir;
        Directory.CreateDirectory(Base);
        Directory.CreateDirectory(Fotos);
        Directory.CreateDirectory(Capturas);
    }
}

/// <summary>Guarda a senha dos equipamentos criptografada e cria clientes ISAPI.</summary>
public class Equipamentos
{
    private readonly IDataProtector _prot;

    public Equipamentos(IDataProtectionProvider dp) => _prot = dp.CreateProtector("senha-dispositivo");

    public string Proteger(string senha) => _prot.Protect(senha);

    public HikClient Cliente(Dispositivo d, TimeSpan? timeout = null) =>
        new(d.Ip, d.Porta, d.Usuario, _prot.Unprotect(d.SenhaProtegida), timeout);
}

/// <summary>Coloca itens na fila de sincronização.</summary>
public static class Fila
{
    /// <summary>
    /// Enfileira o item para um dispositivo (ou para todos os ativos se dispositivoId for null).
    /// Não duplica se já existir o mesmo item pendente.
    /// </summary>
    public static async Task Enfileirar(AppDb db, string tipo, string referencia, int? dispositivoId = null)
    {
        var ids = dispositivoId.HasValue
            ? new List<int> { dispositivoId.Value }
            : await db.Dispositivos.Where(d => d.Ativo).Select(d => d.Id).ToListAsync();

        foreach (var id in ids)
        {
            var pendente = await db.Fila.FirstOrDefaultAsync(j =>
                j.DispositivoId == id && j.Tipo == tipo && j.Referencia == referencia && j.Status == StatusJob.Pendente);
            if (pendente != null)
            {
                pendente.ProximaTentativa = DateTime.Now;   // reprocessa já
                continue;
            }
            db.Fila.Add(new SyncJob { DispositivoId = id, Tipo = tipo, Referencia = referencia });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Envia tudo (regras primeiro, depois pessoas) para um dispositivo.</summary>
    public static async Task SincronizarTudo(AppDb db, int dispositivoId)
    {
        var regras = await db.Regras.Select(r => r.NumeroEquipamento).ToListAsync();
        foreach (var n in regras)
            await Enfileirar(db, TipoJob.Regra, n.ToString(), dispositivoId);

        var pessoas = await db.Pessoas.Select(p => p.EmployeeNo).ToListAsync();
        foreach (var e in pessoas)
            await Enfileirar(db, TipoJob.Pessoa, e, dispositivoId);
    }
}

/// <summary>
/// Processa a fila em segundo plano. Cada item é "idempotente": ele lê o estado ATUAL do
/// banco e deixa o equipamento igual. Se o equipamento estiver offline, tenta de novo
/// com espera crescente (10s, 20s, 40s... até 10 min).
/// </summary>
public class SyncWorker : BackgroundService
{
    private const int MaxTentativas = 50;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SyncWorker> _log;

    public SyncWorker(IServiceScopeFactory scopes, ILogger<SyncWorker> log)
    {
        _scopes = scopes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var ultimaLimpeza = DateTime.MinValue;
        var ultimoRelogio = DateTime.MinValue;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var processou = await ProcessarLote(stop);
                if (DateTime.Now - ultimoRelogio > TimeSpan.FromMinutes(15))
                {
                    await MedirRelogios(stop);
                    ultimoRelogio = DateTime.Now;
                }
                if (DateTime.Now - ultimaLimpeza > TimeSpan.FromHours(6))
                {
                    await Limpar();
                    ultimaLimpeza = DateTime.Now;
                }
                if (processou) continue;
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                _log.LogError(e, "Erro no processamento da fila");
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stop);
        }
    }

    private async Task<bool> ProcessarLote(CancellationToken stop)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var equip = scope.ServiceProvider.GetRequiredService<Equipamentos>();
        var pastas = scope.ServiceProvider.GetRequiredService<Pastas>();

        var agora = DateTime.Now;
        var jobs = await db.Fila
            .Where(j => j.Status == StatusJob.Pendente && j.ProximaTentativa <= agora)
            .OrderBy(j => j.Id)
            .Take(20)
            .ToListAsync(stop);
        if (jobs.Count == 0) return false;

        var dispositivos = await db.Dispositivos.ToDictionaryAsync(d => d.Id, stop);
        var clientes = new Dictionary<int, HikClient>();
        var offline = new HashSet<int>();
        try
        {
            foreach (var job in jobs)
            {
                if (!dispositivos.TryGetValue(job.DispositivoId, out var disp))
                {
                    job.Status = StatusJob.Erro;
                    job.UltimoErro = "Dispositivo excluído.";
                    continue;
                }
                if (offline.Contains(disp.Id))
                {
                    Reagendar(job, "Equipamento sem resposta nesta rodada.");
                    continue;
                }
                if (!clientes.TryGetValue(disp.Id, out var hik))
                    clientes[disp.Id] = hik = equip.Cliente(disp);

                try
                {
                    await Executar(db, pastas, hik, disp, job, stop);
                    job.Status = StatusJob.Ok;
                    job.ConcluidoEm = DateTime.Now;
                    job.UltimoErro = null;
                    disp.UltimoContato = DateTime.Now;
                    disp.UltimoErro = null;
                }
                catch (HikException e)
                {
                    // Sem conexão: não adianta tentar os outros itens desse equipamento agora.
                    if (e.HttpStatus == 0) offline.Add(disp.Id);
                    disp.UltimoErro = e.Message;
                    Reagendar(job, e.Message);
                    _log.LogWarning("Fila {Id} ({Tipo} {Ref}) em {Disp}: {Erro}", job.Id, job.Tipo, job.Referencia, disp.Nome, e.Message);
                }
            }
            await db.SaveChangesAsync(stop);
        }
        finally
        {
            foreach (var c in clientes.Values) c.Dispose();
        }
        return true;
    }

    private static void Reagendar(SyncJob job, string erro)
    {
        job.Tentativas++;
        job.UltimoErro = erro;
        if (job.Tentativas >= MaxTentativas)
        {
            job.Status = StatusJob.Erro;
            return;
        }
        var espera = TimeSpan.FromSeconds(Math.Min(600, 10 * Math.Pow(2, Math.Min(job.Tentativas - 1, 6))));
        job.ProximaTentativa = DateTime.Now + espera;
    }

    private static async Task Executar(AppDb db, Pastas pastas, HikClient hik, Dispositivo disp, SyncJob job, CancellationToken ct)
    {
        switch (job.Tipo)
        {
            case TipoJob.Regra:
            {
                var numero = int.Parse(job.Referencia);
                var regra = await db.Regras.FirstOrDefaultAsync(r => r.NumeroEquipamento == numero, ct);
                if (regra == null)
                    await hik.DesativarRegraAsync(numero, ct);
                else
                    await hik.GravarRegraAsync(numero, regra.Nome, regra.LerHorarios(), ct);
                break;
            }
            case TipoJob.Pessoa:
            {
                var p = await db.Pessoas.Include(x => x.Regra).Include(x => x.Cartoes).Include(x => x.Veiculos)
                    .Include(x => x.Dispositivos)
                    .FirstOrDefaultAsync(x => x.EmployeeNo == job.Referencia, ct);
                // excluída, inativa ou sem acesso a ESTE dispositivo: remove dele
                if (p == null || !p.Ativo || !p.TemAcessoEm(disp.Id))
                {
                    await hik.RemoverPessoaAsync(job.Referencia, ct);
                    break;
                }
                var template = p.Regra?.NumeroEquipamento ?? 1;   // 1 = 24h padrão do equipamento
                await hik.GravarPessoaAsync(p.EmployeeNo, p.Nome, template, p.ValidoDe, p.ValidoAte, ct);
                if (p.FotoArquivo != null)
                {
                    var caminho = Path.Combine(pastas.Fotos, p.FotoArquivo);
                    if (File.Exists(caminho))
                        await hik.EnviarRostoAsync(p.EmployeeNo, await File.ReadAllBytesAsync(caminho, ct), ct);
                }
                await SincronizarCartoes(hik, disp, p, ct);
                break;
            }
            default:
                throw new HikException($"Tipo de item desconhecido: {job.Tipo}", 400);
        }
    }

    /// <summary>Mede o relógio de cada facial ativo (para corrigir o horário dos eventos e avisar na tela).</summary>
    private async Task MedirRelogios(CancellationToken stop)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var equip = scope.ServiceProvider.GetRequiredService<Equipamentos>();
        foreach (var d in await db.Dispositivos.Where(x => x.Ativo).ToListAsync(stop))
        {
            try
            {
                using var hik = equip.Cliente(d, TimeSpan.FromSeconds(6));
                await Api.Endpoints.MedirRelogio(hik, d);
                if (Math.Abs(d.RelogioDiferencaSeg ?? 0) > Hikvision.TraducaoEventos.ToleranciaRelogioSeg)
                    _log.LogWarning("Relógio do dispositivo {Nome} está {Dif} s diferente do servidor.", d.Nome, d.RelogioDiferencaSeg);
            }
            catch (Exception e) when (e is HikException or System.Xml.XmlException) { /* offline: tenta na próxima */ }
        }
        await db.SaveChangesAsync(stop);
    }

    /// <summary>Deixa os cartões da pessoa no equipamento iguais ao banco (cartões e/ou TAGs, conforme o dispositivo).</summary>
    private static async Task SincronizarCartoes(HikClient hik, Dispositivo disp, Pessoa p, CancellationToken ct)
    {
        var desejados = new HashSet<string>();
        if (disp.EnviarCartoes) desejados.UnionWith(p.Cartoes.Select(c => c.Numero));
        if (disp.EnviarTags) desejados.UnionWith(p.Veiculos.Where(v => !string.IsNullOrEmpty(v.Tag)).Select(v => v.Tag!));

        List<string> atuais;
        try
        {
            atuais = await hik.ListarCartoesAsync(p.EmployeeNo, ct);
        }
        catch (HikException e) when (e.SubStatusCode == "notSupport" && desejados.Count == 0)
        {
            return;   // equipamento sem cartão e nada para gravar: tudo certo
        }

        await hik.RemoverCartoesAsync(atuais.Where(c => !desejados.Contains(c)).ToList(), ct);
        foreach (var c in desejados.Where(c => !atuais.Contains(c)))
            await hik.GravarCartaoAsync(p.EmployeeNo, c, ct);
    }

    private async Task Limpar()
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var limite = DateTime.Now.AddDays(-7);
        await db.Fila.Where(j => j.Status == StatusJob.Ok && j.ConcluidoEm < limite).ExecuteDeleteAsync();

        // Fotos capturadas nos eventos: guarda por N dias (Capturas:Dias no appsettings, padrão 30).
        var pastas = scope.ServiceProvider.GetRequiredService<Pastas>();
        var cfg = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var dias = int.TryParse(cfg["Capturas:Dias"], out var d) && d > 0 ? d : 30;
        var corte = DateTime.Now.AddDays(-dias);
        var apagadas = 0;
        foreach (var arq in Directory.EnumerateFiles(pastas.Capturas, "*.jpg"))
        {
            if (File.GetLastWriteTime(arq) >= corte) continue;
            try { File.Delete(arq); apagadas++; } catch (IOException) { }
        }
        if (apagadas > 0) _log.LogInformation("{N} foto(s) de captura com mais de {Dias} dias apagadas.", apagadas, dias);
    }
}
