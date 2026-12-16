# Controle de Acesso (Hikvision / ISAPI)

Sistema próprio de controle de acesso para terminais faciais Hikvision (linha MinMoe / DS-K1T...).
O banco de dados do sistema é a **fonte da verdade**, e tudo o que muda nele é enviado aos equipamentos por uma fila de sincronização.

- **Backend:** ASP.NET Core 8 (minimal API) + EF Core + SQLite
- **Painel web:** HTML/CSS/JS puro, servido pelo próprio backend (pasta `wwwroot`)
- **Equipamento:** ISAPI com autenticação Digest

## Funcionalidades

| Módulo | O que faz |
|---|---|
| **Pessoas** | Cadastro com nome, ID no equipamento, documento, unidade, tipo (morador/funcionário/prestador/visitante), regra de horário, validade (data início/fim), ativo/inativo e **foto do rosto** (reduzida no navegador antes do envio) |
| **Regras de horário** | Até 8 faixas por dia. Cada regra vira template + plano semanal no equipamento, com o mesmo número (2 a 32). Pessoa sem regra usa o template 1 (24h) |
| **Dispositivos** | Cadastro de vários faciais (senha guardada criptografada), teste de conexão, **abrir porta remoto**, sincronizar tudo, configurar envio de eventos, importar histórico |
| **Eventos** | Recebe os acessos **em tempo real** (o facial envia para o servidor), com filtro por nome e por negados. Também importa o histórico das últimas 24h |
| **Sincronização** | Fila com nova tentativa automática (10 s, 20 s, 40 s... até 10 min). Se um facial estiver desligado, recebe tudo quando voltar |
| **Login** | Acesso ao painel protegido por usuário e senha |

## Como rodar

Pré-requisito: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

1. **Defina a senha do painel** em `src/ControleAcesso/appsettings.json`:
   ```json
   "Admin": { "Usuario": "admin", "Senha": "sua-senha-forte" }
   ```
   Enquanto ficar `TROQUE-ESTA-SENHA`, o login é bloqueado.

2. Rode:
   ```
   cd src/ControleAcesso
   dotnet run
   ```

3. Abra `http://localhost:5080`. Para outros computadores da rede, use `http://IP-DO-SERVIDOR:5080` e libere a porta no firewall do Windows (PowerShell como administrador):
   ```powershell
   New-NetFirewallRule -DisplayName "Controle de Acesso" -Direction Inbound -Protocol TCP -LocalPort 5080 -Action Allow
   ```

A porta pode ser trocada em `"Urls"` no `appsettings.json`.

### Para usar em produção
```
dotnet publish src/ControleAcesso -c Release -o publicado
```
Copie a pasta `publicado` para o servidor e rode `ControleAcesso.exe`. Para iniciar junto com o Windows, use o Agendador de Tarefas ou o NSSM.

## Primeiros passos no painel

1. **Dispositivos → + Novo dispositivo:** informe IP, usuário e senha do facial. Ele testa a conexão e pergunta se você quer enviar tudo.
2. **Dispositivos → Receber eventos:** configura o facial para enviar cada acesso para este servidor. Ele detecta o IP sozinho, ou você informa.
3. **Regras de horário → + Nova regra.**
4. **Pessoas → + Nova pessoa:** cadastre com a foto. Acompanhe o envio em **Sincronização** ou no rodapé do cadastro da pessoa.

## ⚠️ Não use no mesmo facial que o Condfy (ou outro sistema)

Dois sistemas gravando no mesmo equipamento desfazem um ao outro. Para testes, use um facial separado. Para produção, este sistema precisa **substituir** o outro naquele equipamento.

Pelo mesmo motivo, não altere regras e pessoas direto no equipamento (ou pelo `painel_facial.py`) num facial gerenciado por este sistema.

## Estrutura

```
src/ControleAcesso/
  Program.cs              configuração (banco, login, fila, arquivos estáticos)
  appsettings.json        porta e senha do painel
  Data/Entidades.cs       Dispositivo, Regra, Pessoa, SyncJob, Evento
  Data/AppDb.cs           EF Core (SQLite)
  Hikvision/HikClient.cs  todas as chamadas ISAPI
  Hikvision/Eventos.cs    leitura e tradução dos eventos
  Sync/Servicos.cs        fila de sincronização + worker em segundo plano
  Api/Endpoints.cs        API REST usada pelo painel
  wwwroot/                painel web
dados/                    (criada ao rodar) banco controle.db, fotos, chaves de criptografia
```

**Backup:** copie a pasta `dados` inteira. Sem a subpasta `chaves`, as senhas dos dispositivos não podem ser lidas e precisam ser digitadas de novo.

## Como funciona a sincronização

Cada item da fila diz apenas "deixe a pessoa X (ou a regra N) no equipamento Y igual ao banco". Na hora de executar, o worker lê o estado **atual** do banco:

- **pessoa ativa:** grava os dados (Modify, e Record se ainda não existir) e envia a foto (FDSetUp, com FaceDataRecord em firmwares antigos);
- **pessoa inativa ou excluída:** remove do equipamento;
- **regra:** grava o plano semanal + o template. Se a regra foi excluída, desativa o template.

Por isso, reprocessar um item é sempre seguro.

## Endpoints ISAPI usados

| Ação | Endpoint |
|---|---|
| Info do equipamento | `GET /ISAPI/System/deviceInfo` |
| Plano semanal | `PUT /ISAPI/AccessControl/UserRightWeekPlanCfg/{n}` |
| Template | `PUT /ISAPI/AccessControl/UserRightPlanTemplate/{n}` |
| Pessoa | `PUT .../UserInfo/Modify`, `POST .../UserInfo/Record`, `PUT .../UserInfo/Delete` |
| Rosto | `PUT /ISAPI/Intelligent/FDLib/FDSetUp` (multipart) |
| Abrir porta | `PUT /ISAPI/AccessControl/RemoteControl/door/1` |
| Eventos em tempo real | `PUT /ISAPI/Event/notification/httpHosts` → o facial faz POST em `/api/eventos/hik` |
| Histórico | `POST /ISAPI/AccessControl/AcsEvent` |

O endpoint `/api/eventos/hik` não exige login (o facial não autentica), mas só aceita chamadas vindas de IPs cadastrados como dispositivo.

## Pendências e próximos passos

- **Códigos de evento:** só os principais estão traduzidos em `Hikvision/Eventos.cs` (rosto liberado/negado, cartão válido, porta travada/destravada). Os outros aparecem como `Evento 5/N`. Para completar, basta acrescentar no dicionário.
- **Importar pessoas** que já estão no facial (para migrar do Condfy).
- **Cartões/tags** (`CardInfo/Record`), **feriados** e **várias portas** por equipamento.
- **Visitantes:** cadastro rápido com validade de algumas horas.
- **Usuários do painel** com níveis de permissão (hoje existe um único admin).
- **Migrations do EF Core** no lugar de `EnsureCreated`, antes de mudar o esquema do banco em produção.
