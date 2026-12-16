using System.Security.Claims;
using System.Security.Cryptography;
using ControleAcesso.Data;

namespace ControleAcesso.Api;

/// <summary>Hash de senha com PBKDF2-SHA256 (nada de senha em texto puro no banco).</summary>
public static class Senhas
{
    private const int Iteracoes = 210_000;

    public static string Hash(string senha)
    {
        var sal = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(senha, sal, Iteracoes, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Iteracoes}${Convert.ToBase64String(sal)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verificar(string senha, string armazenado)
    {
        var p = armazenado.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2" || !int.TryParse(p[1], out var it)) return false;
        var sal = Convert.FromBase64String(p[2]);
        var esperado = Convert.FromBase64String(p[3]);
        var hash = Rfc2898DeriveBytes.Pbkdf2(senha, sal, it, HashAlgorithmName.SHA256, esperado.Length);
        return CryptographicOperations.FixedTimeEquals(hash, esperado);
    }

    public static string? Validar(string? senha) =>
        string.IsNullOrEmpty(senha) || senha.Length < 8 ? "A senha precisa ter pelo menos 8 caracteres." : null;
}

public static class Politicas
{
    /// <summary>Qualquer operador logado (inclui portaria).</summary>
    public const string Portaria = "portaria";
    /// <summary>Operador ou administrador.</summary>
    public const string Operador = "operador";
    /// <summary>Só administrador.</summary>
    public const string Admin = "admin";
}

public static class Auditar
{
    public static string Quem(HttpContext ctx) => ctx.User.Identity?.Name ?? "?";

    public static string? Ip(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip?.IsIPv4MappedToIPv6 == true) ip = ip.MapToIPv4();
        return ip?.ToString();
    }

    /// <summary>Registra a ação (salva junto com o próximo SaveChanges, ou já salva se salvar=true).</summary>
    public static async Task Registrar(AppDb db, HttpContext ctx, string acao, string? detalhe = null, string? quem = null)
    {
        db.Auditoria.Add(new Auditoria
        {
            Operador = quem ?? Quem(ctx),
            Acao = acao,
            Detalhe = detalhe is { Length: > 500 } ? detalhe[..500] : detalhe,
            Ip = Ip(ctx)
        });
        await db.SaveChangesAsync();
    }

    public static int IdOperador(ClaimsPrincipal u) =>
        int.TryParse(u.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : 0;
}
