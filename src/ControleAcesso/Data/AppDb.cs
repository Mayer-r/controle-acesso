using Microsoft.EntityFrameworkCore;

namespace ControleAcesso.Data;

public class AppDb : DbContext
{
    public AppDb(DbContextOptions<AppDb> options) : base(options) { }

    public DbSet<Dispositivo> Dispositivos => Set<Dispositivo>();
    public DbSet<Regra> Regras => Set<Regra>();
    public DbSet<Pessoa> Pessoas => Set<Pessoa>();
    public DbSet<SyncJob> Fila => Set<SyncJob>();
    public DbSet<Evento> Eventos => Set<Evento>();
    public DbSet<Operador> Operadores => Set<Operador>();
    public DbSet<Auditoria> Auditoria => Set<Auditoria>();
    public DbSet<Cartao> Cartoes => Set<Cartao>();
    public DbSet<Veiculo> Veiculos => Set<Veiculo>();
    public DbSet<PessoaDispositivo> PessoaDispositivos => Set<PessoaDispositivo>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<Pessoa>().HasIndex(p => p.EmployeeNo).IsUnique();
        mb.Entity<Pessoa>().HasIndex(p => p.Nome);
        mb.Entity<Regra>().HasIndex(r => r.NumeroEquipamento).IsUnique();
        mb.Entity<Dispositivo>().HasIndex(d => d.Ip).IsUnique();
        mb.Entity<SyncJob>().HasIndex(j => new { j.Status, j.ProximaTentativa });
        mb.Entity<Evento>().HasIndex(e => e.DataHora);
        mb.Entity<Evento>().HasIndex(e => e.Categoria);
        mb.Entity<Evento>().HasIndex(e => new { e.DispositivoId, e.SerialNo });
        mb.Entity<Operador>().HasIndex(o => o.Login).IsUnique();
        mb.Entity<Auditoria>().HasIndex(a => a.DataHora);
        mb.Entity<Cartao>().HasIndex(c => c.Numero).IsUnique();
        mb.Entity<Veiculo>().HasIndex(v => v.Placa).IsUnique();
        mb.Entity<Veiculo>().HasIndex(v => v.Tag).IsUnique();
        mb.Entity<PessoaDispositivo>().HasIndex(x => new { x.PessoaId, x.DispositivoId }).IsUnique();
    }

    /// <summary>
    /// EnsureCreated só cria o banco do zero; num banco que já existe ele não adiciona tabelas novas.
    /// Aqui criamos as tabelas que vieram em versões posteriores, se ainda não existirem.
    /// </summary>
    public void AtualizarEsquema()
    {
        Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "Operadores" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Operadores" PRIMARY KEY AUTOINCREMENT,
                "Login" TEXT NOT NULL,
                "Nome" TEXT NOT NULL,
                "SenhaHash" TEXT NOT NULL,
                "Perfil" TEXT NOT NULL,
                "Ativo" INTEGER NOT NULL,
                "TrocarSenha" INTEGER NOT NULL,
                "Carimbo" TEXT NOT NULL,
                "CriadoEm" TEXT NOT NULL,
                "UltimoAcesso" TEXT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Operadores_Login" ON "Operadores" ("Login");
            CREATE TABLE IF NOT EXISTS "Auditoria" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Auditoria" PRIMARY KEY AUTOINCREMENT,
                "DataHora" TEXT NOT NULL,
                "Operador" TEXT NOT NULL,
                "Acao" TEXT NOT NULL,
                "Detalhe" TEXT NULL,
                "Ip" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_Auditoria_DataHora" ON "Auditoria" ("DataHora");
            CREATE TABLE IF NOT EXISTS "Cartoes" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Cartoes" PRIMARY KEY AUTOINCREMENT,
                "PessoaId" INTEGER NOT NULL,
                "Numero" TEXT NOT NULL,
                "Descricao" TEXT NULL,
                "CriadoEm" TEXT NOT NULL,
                CONSTRAINT "FK_Cartoes_Pessoas_PessoaId" FOREIGN KEY ("PessoaId") REFERENCES "Pessoas" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Cartoes_Numero" ON "Cartoes" ("Numero");
            CREATE INDEX IF NOT EXISTS "IX_Cartoes_PessoaId" ON "Cartoes" ("PessoaId");
            CREATE TABLE IF NOT EXISTS "Veiculos" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Veiculos" PRIMARY KEY AUTOINCREMENT,
                "PessoaId" INTEGER NOT NULL,
                "Placa" TEXT NOT NULL,
                "Marca" TEXT NULL,
                "Modelo" TEXT NULL,
                "Cor" TEXT NULL,
                "Tag" TEXT NULL,
                "CriadoEm" TEXT NOT NULL,
                CONSTRAINT "FK_Veiculos_Pessoas_PessoaId" FOREIGN KEY ("PessoaId") REFERENCES "Pessoas" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Veiculos_Placa" ON "Veiculos" ("Placa");
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_Veiculos_Tag" ON "Veiculos" ("Tag");
            CREATE INDEX IF NOT EXISTS "IX_Veiculos_PessoaId" ON "Veiculos" ("PessoaId");
            CREATE TABLE IF NOT EXISTS "PessoaDispositivos" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_PessoaDispositivos" PRIMARY KEY AUTOINCREMENT,
                "PessoaId" INTEGER NOT NULL,
                "DispositivoId" INTEGER NOT NULL,
                CONSTRAINT "FK_PessoaDispositivos_Pessoas_PessoaId" FOREIGN KEY ("PessoaId") REFERENCES "Pessoas" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_PessoaDispositivos_Dispositivos_DispositivoId" FOREIGN KEY ("DispositivoId") REFERENCES "Dispositivos" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_PessoaDispositivos_PessoaId_DispositivoId" ON "PessoaDispositivos" ("PessoaId", "DispositivoId");
            CREATE INDEX IF NOT EXISTS "IX_PessoaDispositivos_DispositivoId" ON "PessoaDispositivos" ("DispositivoId");
            """);

        // Colunas adicionadas depois: o SQLite não tem "ADD COLUMN IF NOT EXISTS",
        // então conferimos antes se a coluna já existe.
        (string Tabela, string Coluna, string Tipo)[] colunas =
        {
            ("Dispositivos", "EventosFiltro", "TEXT NULL"),
            ("Eventos", "Categoria", "TEXT NOT NULL DEFAULT 'outros'"),
            ("Eventos", "CapturaArquivo", "TEXT NULL"),
            ("Eventos", "CartaoNo", "TEXT NULL"),
            ("Pessoas", "TodosDispositivos", "INTEGER NOT NULL DEFAULT 1"),
            ("Dispositivos", "UltimoEventoRecebido", "TEXT NULL"),
            ("Dispositivos", "EnviarCartoes", "INTEGER NOT NULL DEFAULT 1"),
            ("Dispositivos", "EnviarTags", "INTEGER NOT NULL DEFAULT 0"),
            ("Dispositivos", "RelogioDiferencaSeg", "INTEGER NULL"),
            ("Dispositivos", "RelogioMedidoEm", "TEXT NULL"),
            ("Eventos", "RecebidoEm", "TEXT NULL"),
        };
        var conn = Database.GetDbConnection();
        var abriu = conn.State != System.Data.ConnectionState.Open;
        if (abriu) conn.Open();
        try
        {
            foreach (var (tabela, coluna, tipo) in colunas)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{tabela}') WHERE name = '{coluna}'";
                if (Convert.ToInt64(cmd.ExecuteScalar()) > 0) continue;
                using var alt = conn.CreateCommand();
                alt.CommandText = $"ALTER TABLE \"{tabela}\" ADD COLUMN \"{coluna}\" {tipo}";
                alt.ExecuteNonQuery();
            }
        }
        finally
        {
            if (abriu) conn.Close();
        }
        Database.ExecuteSqlRaw("""CREATE INDEX IF NOT EXISTS "IX_Eventos_Categoria" ON "Eventos" ("Categoria")""");
    }
}
