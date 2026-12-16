using System.Text.Json;

namespace ControleAcesso.Data;

/// <summary>Terminal facial Hikvision cadastrado no sistema.</summary>
public class Dispositivo
{
    public int Id { get; set; }
    public string Nome { get; set; } = "";
    public string Ip { get; set; } = "";
    public int Porta { get; set; } = 80;
    public string Usuario { get; set; } = "admin";
    /// <summary>Senha criptografada com DataProtection (nunca em texto puro).</summary>
    public string SenhaProtegida { get; set; } = "";
    public bool Ativo { get; set; } = true;
    public string? Modelo { get; set; }
    public string? NumeroSerie { get; set; }
    public DateTime? UltimoContato { get; set; }
    public string? UltimoErro { get; set; }
    /// <summary>Quando chegou o último evento (push) deste equipamento — inclui heartbeat.</summary>
    public DateTime? UltimoEventoRecebido { get; set; }
    /// <summary>Relógio do equipamento menos o do servidor, em segundos (positivo = adiantado). Null = não medido.</summary>
    public int? RelogioDiferencaSeg { get; set; }
    public DateTime? RelogioMedidoEm { get; set; }
    /// <summary>Tipos de evento a registrar, separados por vírgula (ex.: "liberado,negado"). Vazio = todos.</summary>
    public string? EventosFiltro { get; set; }
    /// <summary>Grava os cartões das pessoas neste dispositivo.</summary>
    public bool EnviarCartoes { get; set; } = true;
    /// <summary>Grava as TAGs dos veículos (como cartões) neste dispositivo — ex.: controlador da garagem.</summary>
    public bool EnviarTags { get; set; }
}

/// <summary>
/// Regra de horário. No equipamento vira o template (UserRightPlanTemplate) e o
/// plano semanal (UserRightWeekPlanCfg) com o mesmo número.
/// </summary>
public class Regra
{
    public int Id { get; set; }
    public string Nome { get; set; } = "";
    /// <summary>Número do template/plano no equipamento (2..32). O 1 fica reservado para 24h.</summary>
    public int NumeroEquipamento { get; set; }
    /// <summary>JSON: {"Monday":[["08:00","17:00"]], ...}</summary>
    public string HorariosJson { get; set; } = "{}";

    public static readonly string[] Dias =
        { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };

    public Dictionary<string, List<string[]>> LerHorarios()
    {
        var h = JsonSerializer.Deserialize<Dictionary<string, List<string[]>>>(HorariosJson)
                ?? new Dictionary<string, List<string[]>>();
        foreach (var d in Dias)
            if (!h.ContainsKey(d)) h[d] = new List<string[]>();
        return h;
    }
}

public class Pessoa
{
    public int Id { get; set; }
    /// <summary>ID da pessoa no equipamento (employeeNo).</summary>
    public string EmployeeNo { get; set; } = "";
    public string Nome { get; set; } = "";
    public string? Documento { get; set; }
    public string? Unidade { get; set; }
    /// <summary>morador, funcionario, prestador, visitante...</summary>
    public string Tipo { get; set; } = "morador";
    public int? RegraId { get; set; }
    public Regra? Regra { get; set; }
    public DateTime? ValidoDe { get; set; }
    public DateTime? ValidoAte { get; set; }
    public bool Ativo { get; set; } = true;
    public string? FotoArquivo { get; set; }
    public DateTime CriadoEm { get; set; } = DateTime.Now;
    public DateTime AtualizadoEm { get; set; } = DateTime.Now;
    public List<Cartao> Cartoes { get; set; } = new();
    public List<Veiculo> Veiculos { get; set; } = new();
    /// <summary>true = entra em todos os dispositivos (inclusive os cadastrados depois).</summary>
    public bool TodosDispositivos { get; set; } = true;
    /// <summary>Quando TodosDispositivos = false: só estes.</summary>
    public List<PessoaDispositivo> Dispositivos { get; set; } = new();

    public bool TemAcessoEm(int dispositivoId) =>
        TodosDispositivos || Dispositivos.Any(d => d.DispositivoId == dispositivoId);
}

/// <summary>Em quais dispositivos a pessoa tem acesso (quando não é "todos").</summary>
public class PessoaDispositivo
{
    public int Id { get; set; }
    public int PessoaId { get; set; }
    public Pessoa? Pessoa { get; set; }
    public int DispositivoId { get; set; }
    public Dispositivo? Dispositivo { get; set; }
}

/// <summary>Cartão de acesso da pessoa (gravado nos dispositivos com "Enviar cartões").</summary>
public class Cartao
{
    public int Id { get; set; }
    public int PessoaId { get; set; }
    public Pessoa? Pessoa { get; set; }
    /// <summary>Número que o leitor lê (normalmente o decimal impresso no cartão).</summary>
    public string Numero { get; set; } = "";
    public string? Descricao { get; set; }
    public DateTime CriadoEm { get; set; } = DateTime.Now;
}

/// <summary>Veículo da pessoa. A TAG vai como cartão para os dispositivos com "Enviar TAGs de veículo".</summary>
public class Veiculo
{
    public int Id { get; set; }
    public int PessoaId { get; set; }
    public Pessoa? Pessoa { get; set; }
    /// <summary>Sem traço, maiúsculas (ABC1234 ou ABC1D23).</summary>
    public string Placa { get; set; } = "";
    public string? Marca { get; set; }
    public string? Modelo { get; set; }
    public string? Cor { get; set; }
    public string? Tag { get; set; }
    public DateTime CriadoEm { get; set; } = DateTime.Now;
}

public static class TipoJob
{
    /// <summary>Deixa a pessoa no equipamento igual ao banco (cria, atualiza, envia foto ou remove).</summary>
    public const string Pessoa = "Pessoa";
    /// <summary>Deixa a regra no equipamento igual ao banco (grava ou desativa).</summary>
    public const string Regra = "Regra";
}

public static class StatusJob
{
    public const string Pendente = "Pendente";
    public const string Ok = "Ok";
    public const string Erro = "Erro";
}

/// <summary>Item da fila de sincronização banco -> equipamento.</summary>
public class SyncJob
{
    public long Id { get; set; }
    public int DispositivoId { get; set; }
    public string Tipo { get; set; } = "";
    /// <summary>Pessoa: employeeNo. Regra: número no equipamento.</summary>
    public string Referencia { get; set; } = "";
    public string Status { get; set; } = StatusJob.Pendente;
    public int Tentativas { get; set; }
    public DateTime CriadoEm { get; set; } = DateTime.Now;
    public DateTime ProximaTentativa { get; set; } = DateTime.Now;
    public DateTime? ConcluidoEm { get; set; }
    public string? UltimoErro { get; set; }
}

public class Evento
{
    public long Id { get; set; }
    public int? DispositivoId { get; set; }
    public string? DispositivoNome { get; set; }
    public DateTime DataHora { get; set; }
    public string? EmployeeNo { get; set; }
    public string? NomePessoa { get; set; }
    /// <summary>Número do cartão/TAG lido no evento (quando o acesso foi por cartão).</summary>
    public string? CartaoNo { get; set; }
    public int Major { get; set; }
    public int Minor { get; set; }
    public string Descricao { get; set; } = "";
    public bool? Liberado { get; set; }
    /// <summary>Tipo do evento (liberado, negado, porta_tempo...). Ver TraducaoEventos.Tipos.</summary>
    public string Categoria { get; set; } = "outros";
    /// <summary>Foto que o facial capturou no momento do evento (arquivo em dados/capturas).</summary>
    public string? CapturaArquivo { get; set; }
    public long? SerialNo { get; set; }
    /// <summary>Quando o servidor recebeu (a DataHora já vem corrigida se o relógio do facial estiver errado).</summary>
    public DateTime? RecebidoEm { get; set; }
    /// <summary>tempo-real ou importado</summary>
    public string Origem { get; set; } = "tempo-real";
}

public static class Perfis
{
    public const string Admin = "admin";
    public const string Operador = "operador";
    public const string Portaria = "portaria";
    public static readonly string[] Todos = { Admin, Operador, Portaria };
}

/// <summary>Usuário que acessa o painel.</summary>
public class Operador
{
    public int Id { get; set; }
    /// <summary>Login sempre em minúsculas.</summary>
    public string Login { get; set; } = "";
    public string Nome { get; set; } = "";
    public string SenhaHash { get; set; } = "";
    public string Perfil { get; set; } = Perfis.Portaria;
    public bool Ativo { get; set; } = true;
    /// <summary>Obriga a trocar a senha no próximo acesso (senha criada/resetada pelo admin).</summary>
    public bool TrocarSenha { get; set; }
    /// <summary>Muda quando senha/perfil/ativo mudam: derruba as sessões abertas desse operador.</summary>
    public string Carimbo { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CriadoEm { get; set; } = DateTime.Now;
    public DateTime? UltimoAcesso { get; set; }
}

/// <summary>Registro de quem fez o quê no sistema.</summary>
public class Auditoria
{
    public long Id { get; set; }
    public DateTime DataHora { get; set; } = DateTime.Now;
    public string Operador { get; set; } = "";
    public string Acao { get; set; } = "";
    public string? Detalhe { get; set; }
    public string? Ip { get; set; }
}
