# Conector do Claude (MCP) — Plano de Implementação

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Servidor MCP em `/mcp`, protegido por OAuth 2.1 feito no próprio app (login com e-mail e senha do ProtocoloApp), para o Claude consultar o dia e o ciclo e registrar check-ins, marcações de Hoje, cardio e desvios com as mesmas regras do sync. Inclui a tela Configurações → Conexões para desconectar.

**Architecture:**
- Features novas em `backend/src/ProtocoloApp.Api/Features/`:
  - `OAuth/`: metadados, registro dinâmico, authorize (HTML), token, revoke, conexões;
  - `Mcp/`: servidor, ferramentas, opções, validação de datas e mesclagem de check-in.
- Refatorações sem mudança de comportamento, para reuso:
  - `SyncPushService`, tirado de `PushEndpoint`;
  - `DayPlanLoader`, tirado de `ReminderScheduler.BuildDayAsync`;
  - `CredentialChecker`, tirado de `AuthEndpoints.LoginAsync`.
- As ferramentas montam `SyncChange` e chamam `SyncPushService`, um lote por chamada. Os aparelhos recebem pelo pull.
- Front: só a página `/configuracoes/conexoes` e a fixture compartilhada de pontuação do dia.

**Tech Stack:** .NET 10, `ModelContextProtocol.AspNetCore` (Streamable HTTP, stateless), JwtBearer (segundo esquema), ASP.NET Antiforgery, EF Core/Npgsql; React 19, openapi-fetch, Vitest.

**Spec:** `docs/superpowers/specs/2026-12-05-conector-claude-design.md`

## Global Constraints

- **Regras do `CLAUDE.md`:**
  - código, rotas e nomes em inglês; UI e textos das ferramentas em pt-BR;
  - **nenhum dado real**: usuários, protocolos e check-ins de teste são fictícios;
  - commits sem marca do Claude (sem `Co-Authored-By`, sem rodapé);
  - branch `feat/conector-claude`; merge em `main` só com OK do Gabriel.
- **Logs:** nunca argumentos ou resultados de ferramenta, códigos, tokens, `code_verifier`, senha ou e-mail. Só o nome da ferramenta, o status (`ok` | `rule_error` | `failed`), a duração e contagens. Do OAuth, só o tipo de grant e o código do erro.
- **Desligado por padrão:** `Mcp:Enabled=false` → nada novo é mapeado (404). Com `true`, `Mcp:PublicBaseUrl` é obrigatória (`ValidateOnStart`, menos nas ferramentas de build, como `AuthSetup.IsBuildTool`).
- **Fora do OpenAPI:** `/mcp`, `/oauth/*` e `/.well-known/*` com `.ExcludeFromDescription()`. `GET/DELETE /api/oauth/connections` entram (Task 9, com `[codegen]`).
- **Ids:**
  - marca = `AdherenceIds.For`;
  - check-in = `CheckinIds.For` (novo, Task 2);
  - desvio = `Guid.CreateVersion7()`.
- **Datas:** "hoje" no fuso do `IZoneProvider` (America/Sao_Paulo). Futuro → `future_date`; mais de `Mcp:MaxDaysBack` (35) para trás → `too_old`.
- **`ClientUpdatedAt`** das mudanças do conector = `clock.GetUtcNow()` (o `SyncPushService` normaliza).
- **Migrations:** EF só pelo Codegen: um commit com `[migration:OAuthConnector]` (Task 4, a única), depois `git pull` do commit do bot. Endpoint REST novo: `[codegen]`, depois `npm run gen:api`.
- **Testes:**
  - unitários: `cd backend && dotnet test tests/ProtocoloApp.UnitTests`;
  - integração (Testcontainers): só no CI ou no dev box; acompanhar com `gh api`;
  - front: `cd frontend && npm run lint && npm test`.
- **Visual:** só `src/ui` (`Card`, `ListRow`, `Sheet`, `Button`, `ui/styles.ts`). A página do OAuth usa um CSS estático pequeno em `wwwroot`, com as cores do tema claro.

### Contrato (fixo; tasks paralelas dependem dele)

- **`McpOptions`** (seção `Mcp`): `Enabled` (false), `PublicBaseUrl` (string), `AllowedRedirectUris` (padrão `https://claude.ai/api/mcp/auth_callback`, `https://claude.com/api/mcp/auth_callback`), `MaxDaysBack` (35), `AccessTokenMinutes` (60). `ResourceUrl` = `PublicBaseUrl` sem barra final + `/mcp`.
- **Esquema JWT** `McpBearer`: mesmo emissor e chave do `AuthOptions`, `ValidAudience = ResourceUrl`. A política `Mcp` exige esse esquema e a claim `scope` contendo `protocolo`.
- **Claims do access token do conector:** `sub`, `jti`, `aud = ResourceUrl`, `scope = "protocolo"`, `client_id`.
- **`SyncPushService.ApplyAsync(Guid userId, IReadOnlyList<SyncChange> changes, CancellationToken ct) → IReadOnlyList<SyncChangeResult>`:** a mesma semântica do push atual (transação, lock, savepoint por mudança, skew de 5 min, `ChangeTracker.Clear`).
- **`DayPlanLoader.LoadAsync(AppDbContext db, Guid userId, DateOnly date, CancellationToken ct) → DayPlan`**.
- **`CredentialChecker.CheckAsync(string email, string password) → AppUser?`**: mesmo custo com e-mail inexistente, lockout, reset da contagem no sucesso.
- **Ferramentas, nomes e argumentos** (snake_case nos argumentos e no `structuredContent`), como na spec 3.1:
  - `get_day(date?)`;
  - `get_cycle_summary()`;
  - `mark_targets(date?, marks[1..30]{target_type, target_key, status, reason?, note?})`;
  - `save_morning_checkin(date?, sleep_quality, energy_wake, bowel, weight_kg?)`;
  - `save_evening_checkin(date?, energy_day?, anxiety?, water_l?, stress?, mood?, note?)`;
  - `log_cardio(date?, status, minutes?, reason?, note?)`;
  - `add_diet_deviation(date?, description, meal_key?, time?, quantity?)`;
  - `remove_diet_deviation(id)`.
- **Códigos de erro das ferramentas:** `future_date`, `too_old`, `unknown_target`, `invalid_reason`, `not_found`, `invalid_payload:<campo>`, `rejected:<código do sync>`.

---

## Task 1: Refatorações sem mudança de comportamento

**Files:** `Features/Sync/PushEndpoint.cs`, `Features/Sync/SyncPushService.cs` (novo), `Features/Push/ReminderScheduler.cs`, `Features/Today/DayPlanLoader.cs` (novo), `Features/Auth/AuthEndpoints.cs`, `Features/Auth/CredentialChecker.cs` (novo).

- [ ] Mover o laço de `PushEndpoint.HandleAsync` (do `BeginTransactionAsync` ao `CommitAsync`, com `ApplyAsync`, `Normalize` e `IsConstraintViolation`) para `SyncPushService` (scoped). O endpoint continua validando o request e logando os totais.
- [ ] Mover `BuildDayAsync` e `LocalDate` de `ReminderScheduler` para `DayPlanLoader`, recebendo o fuso do `IZoneProvider`, e fazer o agendador usá-lo.
- [ ] Mover a checagem de credenciais de `LoginAsync` para `CredentialChecker` (scoped), incluindo `DummyUser`/`_dummyHash`.
- [ ] Registrar os três serviços no `Program.cs`.
- [ ] Verificar: `dotnet build` sem diff no `openapi.json`; unitários verdes; CI verde (os testes de integração do sync, do login e dos lembretes seguram o comportamento).
- [ ] Commit: `refactor: extract sync push, day plan loader and credential checker`.

## Task 2: Ids e pontuação do dia compartilhados com o front

**Files:** `fixtures/id-cases.json`, `fixtures/day-score-cases.json`, `frontend/scripts/gen-id-cases.mjs` (novo), `frontend/src/data/ids.test.ts`, `frontend/src/domain/progress.test.ts`, `Features/Today/CheckinIds.cs` (novo), `Features/Today/DayScore.cs` (novo), testes unitários correspondentes.

- [ ] Script no front que gera `fixtures/id-cases.json` com `checkinIdForDate` e `adherenceLogId` para 6 casos fictícios (usuários `00000000-0000-4000-8000-00000000000x`, datas variadas, chaves com `:` e `_`). Teste no Vitest confere que o arquivo bate com as funções.
- [ ] `CheckinIds.For(Guid userId, DateOnly date)` com `AdherenceIds.NameBased(AdherenceIds.Namespace, "{userId:D}:daily_checkin:{yyyy-MM-dd}")`. Teste unitário lê a fixture e confere os dois tipos de id.
- [ ] `fixtures/day-score-cases.json`: plano do dia (alvos), estados, desvios, `isToday`/`now`, `cardioOptional` → `{done, partial, planned, ratio}` do dia e da dieta. Casos: dia vazio, só refeições, parcial, desvios, cardio não marcado, alvos futuros de hoje.
- [ ] Teste do front que roda a fixture contra `dayScore`/`buildDayInfo`.
- [ ] `DayScore` no back (port fiel), com teste unitário pela mesma fixture.
- [ ] Commit: `feat: shared id and day score fixtures; server CheckinIds and DayScore`.

## Task 3: Opções, pacote e esqueleto desligado

**Files:** `backend/Directory.Packages.props`, `ProtocoloApp.Api.csproj`, `Features/Mcp/McpOptions.cs`, `Features/Mcp/McpSetup.cs`, `Program.cs`, `tests/.../Mcp/McpDisabledTests.cs`.

- [ ] Adicionar `ModelContextProtocol.AspNetCore`, na versão estável mais nova do NuGet (conferir), ao `Directory.Packages.props` e ao csproj da API. Para os testes: `ModelContextProtocol` (cliente) no projeto de integração.
- [ ] `McpOptions` com validação (`PublicBaseUrl` absoluta `https`, ou `http` só para loopback nos testes; `AllowedRedirectUris` absolutas; `MaxDaysBack` de 1 a 365; `AccessTokenMinutes` de 5 a 1440), `ValidateOnStart` só quando `Enabled`.
- [ ] `McpSetup.AddMcpConnector(services, configuration)` e `MapMcpConnector(app)`: com `Enabled=false`, não registram nem mapeiam nada.
- [ ] Teste de integração: com o padrão, `GET /mcp`, `/oauth/authorize` e `/.well-known/oauth-authorization-server` → 404.
- [ ] Commit: `feat: mcp connector options and package (disabled by default)`.

## Task 4: Modelo de dados do OAuth

**Files:** `Features/OAuth/OAuthClient.cs`, `OAuthAuthorizationCode.cs`, `OAuthConfigurations.cs`, `Shared/Data/AppDbContext.cs`, `Features/Auth/RefreshToken.cs`, `Features/Auth/TokenService.cs`, testes de integração de `TokenService`.

- [ ] Entidades e configuração conforme a spec 2.5 (índices únicos em `client_id` e `code_hash`; `redirect_uris` como `text[]`; FKs). Nenhuma implementa `ISyncEntity`.
- [ ] `RefreshToken.OAuthClientId` (`Guid?`, FK para `oauth_clients.id`).
- [ ] `TokenService`:
  - `IssueRefreshTokenAsync(userId, familyId, oauthClientId?)`;
  - `RotateAsync(raw, expectedOAuthClientId?)`: família de outro cliente (ou do app quando se espera cliente, e vice-versa) → `InvalidRefreshTokenException` **sem revogar nada**;
  - `CreateAccessToken(user, audience, lifetime, extraClaims)` (sobrecarga), mantendo a atual para o app;
  - `RevokeClientFamiliesAsync(oauthClientId)`.
- [ ] Commit com `[migration:OAuthConnector]`; esperar o commit do bot e dar `git pull`.
- [ ] Testes: rotação do conector, cliente errado não revoga, refresh do app recusado como conector e vice-versa, logout do app não derruba família do conector.

## Task 5: Endpoints do OAuth

**Files:** `Features/OAuth/OAuthMetadataEndpoints.cs`, `RegisterEndpoint.cs`, `AuthorizeEndpoints.cs`, `AuthorizePage.cs` (HTML), `TokenEndpoint.cs`, `RevokeEndpoint.cs`, `Pkce.cs`, `wwwroot/oauth.css`, `Shared/Http/RateLimitSetup.cs`, testes unitários (`Pkce`, lista de redirect) e de integração (`OAuthFlowTests`).

- [ ] `GET /.well-known/oauth-authorization-server` (spec 2.1).
- [ ] `POST /oauth/register` (JSON, RFC 7591, spec 2.2), com política de rate limit `OAuthRegister` (10/h por IP) e o teto de 20 clientes.
- [ ] `GET /oauth/authorize`:
  - valida os parâmetros (spec 2.3);
  - página HTML com `HtmlEncoder` em todo valor ecoado e os campos ocultos dos parâmetros;
  - token do `IAntiforgery`;
  - cabeçalhos de segurança e `Cache-Control: no-store`.
- [ ] `POST /oauth/authorize`:
  - antiforgery; política `AuthPolicy`; `CredentialChecker`;
  - código (32 bytes, SHA-256 hex maiúsculo como `TokenService`, 5 min);
  - limpeza dos códigos vencidos há mais de 1 dia;
  - 302 com `code` e `state`; Cancelar → `access_denied`.
- [ ] `POST /oauth/token` (form):
  - `authorization_code` com PKCE S256 (`Pkce.Verify`, comparação em tempo constante) e gasto condicional do código; código reutilizado → revoga `refresh_family_id`;
  - `refresh_token` com `RotateAsync(raw, clientId)`;
  - erros JSON da RFC 6749; `Cache-Control: no-store`; atualiza `last_used_at` do cliente.
- [ ] `POST /oauth/revoke` (RFC 7009).
- [ ] Esquema `McpBearer` e política `Mcp` no `AuthSetup` (sem mudar o esquema padrão).
- [ ] Testes de integração da spec 7 (bloco OAuth), incluindo: 302 só para `redirect_uri` registrada; erro de cliente sem redirecionar; antiforgery ausente → 400; senha errada 5 vezes → lockout com a mesma mensagem.
- [ ] Commit: `feat: oauth authorization server for the mcp connector`.

## Task 6: Esqueleto do servidor MCP e teste real

**Files:** `Features/Mcp/McpSetup.cs`, `Features/Mcp/McpToolLogging.cs`, `Features/Mcp/Tools/PingTools.cs` (temporário), testes de integração `McpAuthTests`.

- [ ] `AddAuthentication().AddMcp(o => o.ResourceMetadata = { Resource = ResourceUrl, AuthorizationServers = { PublicBaseUrl }, ScopesSupported = ["protocolo"] })` como esquema de challenge **só da rota `/mcp`**; `/api` continua respondendo 401 em problem details.
- [ ] Metadados RFC 9728 também em `/.well-known/oauth-protected-resource/mcp`.
- [ ] `AddMcpServer().WithHttpTransport(Stateless)`, nome, título e instruções (spec 3).
- [ ] `MapMcp("/mcp").RequireAuthorization("Mcp").RequireRateLimiting("Mcp")` (60/min por `sub`).
- [ ] Filtro ou wrapper de log por ferramenta (nome, status, duração) sem argumentos.
- [ ] Ferramenta temporária `whoami` (só leitura, devolve `{ connected: true }`), removida na Task 7.
- [ ] Testes:
  - 401 com `WWW-Authenticate` contendo `resource_metadata`;
  - token do app recusado em `/mcp`; token do conector recusado em `/api`;
  - cliente do SDK lista as ferramentas e chama `whoami`.
- [ ] Commit e push; abrir o PR em draft.
- [ ] **Checkpoint com o Gabriel:** na prévia do PR, ligar `Mcp__Enabled` e `Mcp__PublicBaseUrl` (URL da prévia) e adicionar o conector personalizado no claude.ai. Confirmar login, Permitir e `whoami`. Se a troca do código falhar, investigar antes de seguir (ver Riscos da spec).

## Task 7: Ferramentas de leitura

**Files:** `Features/Mcp/Tools/DayTools.cs`, `Features/Mcp/McpDates.cs`, `Features/Mcp/DayView.cs`, `Features/Mcp/Tools/CycleTools.cs`, testes unitários (`McpDates`) e de integração (`DayToolsTests`, `CycleToolsTests`).

- [ ] `McpDates.Resolve(string? date, IZoneProvider, TimeProvider, maxDaysBack)` → `DateOnly` ou erro (`invalid_payload:date`, `future_date`, `too_old`).
- [ ] `get_day`:
  - `DayPlanLoader`; estados de `adherence_log` da data, com a regra de check-in de `AddCheckinPartsDoneAsync` (mover para um helper comum, usado pelo agendador e pelo `DayView`);
  - `category` dos itens do protocolo; `daily_checkin` e `diet_deviation` da data;
  - `diet_adherence_pct` e `day_progress_pct` via `DayScore`.
- [ ] `get_cycle_summary` sobre `UpdateMetricsLoader`/`AdherenceMetrics` do ciclo não enviado mais recente; `status: "no_protocol"` sem protocolo.
- [ ] `outputSchema` declarado nas duas; texto pt-BR curto (ex.: "Sábado, 31/01: 6 de 9 feitos, dieta 87,5%.").
- [ ] Remover `whoami`.
- [ ] Testes com protocolo e ficha fictícios (reaproveitar os helpers de `PlanApi`/`TodaySyncTests`), cobrindo dia de treino, dia de descanso, data inválida e sem protocolo.
- [ ] Commit: `feat: mcp read tools (day and cycle)`.

## Task 8: Ferramentas de escrita

**Files:** `Features/Mcp/Tools/MarkTools.cs`, `CheckinTools.cs`, `CardioTools.cs`, `DeviationTools.cs`, `Features/Mcp/CheckinMerge.cs`, testes unitários (`CheckinMerge`) e de integração (um arquivo por ferramenta).

- [ ] `mark_targets`: valida cada chave contra os alvos do dia; recusa `cardio`, `workout` e `checkin` com mensagem explicativa; `reason` por `AdherenceLog.IsReasonAllowed`; `clear` → `SyncOp.Delete`; um `SyncPushService.ApplyAsync` para todas as marcas; resultado por marca.
- [ ] `CheckinMerge`: dada a linha salva e os argumentos (com distinção entre ausente e `null` explícito), monta o payload da parte com todos os campos dela.
- [ ] `save_morning_checkin` e `save_evening_checkin`: payload com `parts`, mais a marca `checkin_morning` ou `checkin_evening` `done` quando a parte fica completa (noite só com água/nota → sem marca), no mesmo lote.
- [ ] `log_cardio`: regra de `setCardio` (marca; fora de `partial`, a parte `cardio` do check-in; `clear` sem linha não cria linha; `minutes` ausente mantém).
- [ ] `add_diet_deviation` (valida `meal_key` contra as refeições do dia) e `remove_diet_deviation` (id de outro usuário ou inexistente → `not_found`).
- [ ] Testes:
  - o pull de um "aparelho" depois de cada ferramenta recebe a linha com o id esperado;
  - check-in e marca juntos ou nenhum (forçar `rejected` no segundo e conferir o primeiro);
  - mesclagem: noite completa e depois só água mantém as escalas e a nota;
  - mudança posterior de aparelho ganha (LWW);
  - `unknown_target` lista as chaves válidas.
- [ ] Commit: `feat: mcp write tools (marks, check-ins, cardio, deviations)`.

## Task 9: Conexões no app

**Files:** `Features/OAuth/ConnectionEndpoints.cs`, `frontend/src/features/settings/ConnectionsPage.tsx` (+ teste), `frontend/src/routes.tsx`, item em Configurações.

- [ ] `GET /api/oauth/connections` → `[{ id, clientName, connectedAt, lastUsedAt }]`, só clientes não revogados com família viva.
- [ ] `DELETE /api/oauth/connections/{id}` → revoga as famílias (`RevokeClientFamiliesAsync`), marca `revoked_at`, 204. Id de outro dono ou desconhecido → 404.
- [ ] Commit com `[codegen]`; `git pull`; `npm run gen:api`.
- [ ] Página "Conexões": lista com `ListRow` ("Conectado em 05/12/2026 · Último uso há 2 h"), **Desconectar** com confirmação em `Sheet`, estado vazio "Nenhum app conectado.", erro offline "Sem conexão. Tente de novo quando estiver online."
- [ ] Testes: Vitest da página; integração das duas rotas (refresh recusado depois do DELETE).
- [ ] Commit: `feat: connections settings page`.

## Task 10: Documentação

**Files:** `README.md`, `docs/runbooks/deploy-coolify.md`, `docs/backlog.md`.

- [ ] README: seção "Conector do Claude" (o que faz, como conectar, como desconectar, o que o Claude passa a ver) e a linha na tabela de documentação.
- [ ] Runbook: passo novo com as variáveis `Mcp__*`, a exceção na Cloudflare para `/mcp`, `/oauth/*` e `/.well-known/*`, e como testar com a prévia.
- [ ] Backlog: item em "Feito" ao fim.
- [ ] Commit: `docs: mcp connector`.

## Task 11: Fechamento

- [ ] CI verde em todos os jobs; `openapi.json` sem diff pendente.
- [ ] Teste real na prévia: conectar, `get_day`, `save_morning_checkin` com dado fictício num dia de teste, conferir no app da prévia, desconectar em Conexões e ver o Claude perder o acesso.
- [ ] PR fora de draft com o resumo, as variáveis do Coolify e o roteiro de teste. Merge só com OK do Gabriel.
