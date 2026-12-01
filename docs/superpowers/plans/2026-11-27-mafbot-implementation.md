# Asterly Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build Asterly, a runtime-configurable multi-bot chat platform using .NET 11, Microsoft Agent Framework, AG-UI SSE streaming, SQLite, and a React (`pnpm`) frontend with a main Chat view and a separate Settings section.

**Architecture:** An ASP.NET Core (.NET 11) backend persists bots, rooms, messages, LLM endpoints, and plugin/MCP registry entries in SQLite, instantiates MAF `AIAgent` instances at runtime via a generic OpenAI-compatible `IChatClient` (`freellmapi`), and coordinates multi-bot turns and Human-in-the-Loop (HITL) approvals via `Microsoft.Agents.AI.Workflows` streamed over AG-UI SSE to a React + TypeScript (`pnpm`) frontend.

**Tech Stack:** .NET 11 (`11.0.100`), ASP.NET Core, `Microsoft.Agents.AI`, `Microsoft.Agents.AI.Workflows`, `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`, `Microsoft.Agents.AI.OpenAI`, EF Core SQLite, xUnit, React, TypeScript, Vite, Tailwind CSS, `pnpm`, Vitest.

**Spec:** [2026-11-27-mafbot-design.md](file:///d:/Git/Ale/MAFBot/docs/superpowers/specs/2026-11-27-mafbot-design.md)

## Global Constraints

- Backend must target **.NET 11** (`net11.0`, SDK `11.0.100`).
- Frontend must use **React** managed with **pnpm** (never npm).
- Communication between backend agents and frontend must use **AG-UI** over Server-Sent Events (SSE).
- Bots must be creatable, editable, enabled/disabled, and deletable **at runtime** without restarting the backend, persisted in local **SQLite**.
- Generic OpenAI-compatible `IChatClient` (`BaseUrl`, `ApiKey`, `ModelId`) must support local `freellmapi` out of the box.
- UI consists of two main areas: a **normal multi-bot Chat** (with rooms, `@mentions`, Stop button, and inline HITL approval cards) and a **separate Settings section** (for Bots, LLM Endpoints, and future Plugins/MCP).
- `.gitignore` must exclude `.superpowers/`, `bin/`, `obj/`, `node_modules/`, `dist/`, and local `*.db*` files.

## Review Focus

1. **Infinite multi-bot conversation loop:** Bots repeatedly select each other -> Task 5 & 6 tests verify `MaxConsecutiveTurns` (default 6) halts the round and `/api/rooms/{id}/stop` cancels an active run immediately.
2. **Malformed orchestrator speaker selection from local LLM:** `freellmapi` returns unknown bot name, whitespace, or markdown around the handle -> Task 5 tests verify case-insensitive matching and graceful round termination on unrecognized output.
3. **Offline `freellmapi` or missing native tool calling:** Local endpoint is unreachable or doesn't support OpenAI tool calls -> Task 4, 5 & 6 tests verify prompt-based fallback and clean `RUN_ERROR` SSE emission without unhandled exceptions.
4. **Duplicate or invalid bot handles (`Name`):** Creating two bots with the same handle or invalid characters -> Task 3 tests verify 400/409 validation responses.
5. **Browser refresh while HITL approval is pending:** Page reloads before human clicks Approve/Reject -> Task 2, 5 & 7 tests verify `PendingApproval` is loaded from SQLite and still actionable.

---

### Task 1: Repository & Solution Scaffolding

**Files:**
- Create: `.gitignore`
- Create: `MAFBot.sln`
- Create: `src/MAFBot.Api/MAFBot.Api.csproj`
- Create: `src/MAFBot.Api/Program.cs`
- Create: `tests/MAFBot.Api.Tests/MAFBot.Api.Tests.csproj`
- Create: `tests/MAFBot.Api.Tests/HealthEndpointTests.cs`
- Create: `src/mafbot-web/package.json` (via `pnpm create vite`)

**Interfaces:**
- Produces: `Program` partial class in `MAFBot.Api` for `WebApplicationFactory<Program>`, `GET /api/health` returning `200 OK` `{ "status": "ok" }`.

- [ ] **Step 1: Initialize git repo and `.gitignore`**

Create `.gitignore` excluding `.superpowers/`, `bin/`, `obj/`, `node_modules/`, `dist/`, `*.db`, `*.db-shm`, `*.db-wal`, `.vs/`, `.vscode/`. Run `git init`.

- [ ] **Step 2: Scaffold .NET 11 API and xUnit test project**

Create `MAFBot.sln`, `src/MAFBot.Api/MAFBot.Api.csproj` (`net11.0`, `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.Agents.AI`, `Microsoft.Agents.AI.Workflows`, `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`, `Microsoft.Agents.AI.OpenAI` with `--prerelease` if required), and `tests/MAFBot.Api.Tests/MAFBot.Api.Tests.csproj` (`net11.0`, `xunit`, `Microsoft.AspNetCore.Mvc.Testing`).

- [ ] **Step 3: Write failing health endpoint test in `tests/MAFBot.Api.Tests/HealthEndpointTests.cs`**

```csharp
[Fact]
public async Task GetHealth_ReturnsOk()
{
    var client = _factory.CreateClient();
    var response = await client.GetAsync("/api/health");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
}
```

- [ ] **Step 4: Run test to verify it fails**

Run: `dotnet test`
Expected: FAIL (404 NotFound or missing `Program` entry).

- [ ] **Step 5: Implement minimal `Program.cs` with `GET /api/health` and `public partial class Program {}`**

Run: `dotnet test`
Expected: PASS.

- [ ] **Step 6: Scaffold React + TypeScript + Vite + Tailwind + Vitest frontend with `pnpm`**

In `src/mafbot-web`, scaffold with `pnpm create vite . --template react-ts`, install `react-router-dom`, `lucide-react`, `@ag-ui/client` (or SSE helper), `tailwindcss`, and dev dependencies `vitest`, `@testing-library/react`, `@testing-library/jest-dom`, `jsdom`. Verify `pnpm build` succeeds.

- [ ] **Step 7: Commit**

```bash
git add .gitignore MAFBot.sln src/ tests/
git commit -m "chore: scaffold .NET 11 API, xUnit tests, and React pnpm frontend"
```

---

### Task 2: Domain Models & SQLite Persistence (`MafBotDbContext`)

**Files:**
- Create: `src/MAFBot.Api/Data/Entities.cs`
- Create: `src/MAFBot.Api/Data/MafBotDbContext.cs`
- Create: `src/MAFBot.Api/Data/DbSeeder.cs`
- Modify: `src/MAFBot.Api/Program.cs`
- Test: `tests/MAFBot.Api.Tests/PersistenceTests.cs`

**Interfaces:**
- Produces:
  - `ApprovalPolicy` enum (`None`, `CriticalOnly`, `Always`)
  - Entities: `LlmEndpoint`, `BotDefinition` (including `AvatarIcon` and `AvatarColor` for customizable bot avatars/initials & colors), `ChatRoom`, `RoomBot`, `ChatMessage`, `PendingApproval`, `PluginRegistryEntry`
  - `MafBotDbContext : DbContext`
  - `DbSeeder.SeedAsync(MafBotDbContext db)`

- [ ] **Step 1: Write failing persistence & seeding tests in `tests/MAFBot.Api.Tests/PersistenceTests.cs`**

Test that `DbSeeder.SeedAsync` creates default `freellmapi` `LlmEndpoint`, default `#generale` `ChatRoom`, and 2 starter bots (`Researcher`, `Critic`) linked via `RoomBot`, is idempotent on second call, and persists `PendingApproval` linked to a `ChatRoom`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter PersistenceTests`
Expected: FAIL (missing `MafBotDbContext` / entities).

- [ ] **Step 3: Implement `Entities.cs`, `MafBotDbContext.cs`, `DbSeeder.cs`, and register SQLite in `Program.cs`**

Use SQLite connection string from `Configuration` (default `Data Source=mafbot.db`) and call `EnsureCreatedAsync()` + `DbSeeder.SeedAsync` on startup.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter PersistenceTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/MAFBot.Api/Data/ src/MAFBot.Api/Program.cs tests/MAFBot.Api.Tests/PersistenceTests.cs
git commit -m "feat(data): add SQLite entities, DbContext, and default seeding"
```

---

### Task 3: Settings & Room Management REST API

**Files:**
- Create: `src/MAFBot.Api/Endpoints/BotsEndpoints.cs`
- Create: `src/MAFBot.Api/Endpoints/LlmEndpointsApi.cs`
- Create: `src/MAFBot.Api/Endpoints/RoomsEndpoints.cs`
- Create: `src/MAFBot.Api/Endpoints/PluginsEndpoints.cs`
- Modify: `src/MAFBot.Api/Program.cs`
- Test: `tests/MAFBot.Api.Tests/SettingsApiTests.cs`

**Interfaces:**
- Consumes: `MafBotDbContext`, `IHttpClientFactory`
- Produces:
  - `/api/bots` (`GET`, `POST`, `PUT /{id}`, `DELETE /{id}`)
  - `/api/endpoints` (`GET`, `POST`, `PUT /{id}`, `DELETE /{id}`, `POST /{id}/discover-models`)
  - `/api/rooms` (`GET`, `POST`, `PUT /{id}`, `DELETE /{id}`, `PUT /{id}/bots`, `GET /{id}/messages`, `GET /{id}/approvals`)
  - `/api/plugins` (`GET`, `POST`, `PUT /{id}`, `DELETE /{id}`)

- [ ] **Step 1: Write failing API tests in `tests/MAFBot.Api.Tests/SettingsApiTests.cs`**

Test bot CRUD, duplicate handle (`Name`) returning `409 Conflict`, invalid handle (spaces/empty) returning `400 BadRequest`, room creation & `PUT /api/rooms/{id}/bots`, plugin CRUD, and `POST /api/endpoints/{id}/discover-models` using mocked `HttpMessageHandler`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter SettingsApiTests`
Expected: FAIL (404 NotFound).

- [ ] **Step 3: Implement Minimal API endpoint groups and map them in `Program.cs`**

Validate bot `Name` matches `^[a-zA-Z0-9_-]{2,32}$` and is unique (case-insensitive).

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter SettingsApiTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/MAFBot.Api/Endpoints/ src/MAFBot.Api/Program.cs tests/MAFBot.Api.Tests/SettingsApiTests.cs
git commit -m "feat(api): add runtime CRUD endpoints for bots, rooms, LLM endpoints, and plugins"
```

---

### Task 4: Generic OpenAI-Compatible `IChatClient` Factory & Runtime `AIAgent` Builder

**Files:**
- Create: `src/MAFBot.Api/Agents/ILlmClientFactory.cs`
- Create: `src/MAFBot.Api/Agents/OpenAiCompatibleClientFactory.cs`
- Create: `src/MAFBot.Api/Agents/IRuntimeAgentFactory.cs`
- Create: `src/MAFBot.Api/Agents/RuntimeAgentFactory.cs`
- Create: `src/MAFBot.Api/Agents/CriticalDecisionTools.cs`
- Modify: `src/MAFBot.Api/Program.cs`
- Test: `tests/MAFBot.Api.Tests/RuntimeAgentFactoryTests.cs`

**Interfaces:**
- Consumes: `BotDefinition`, `LlmEndpoint`
- Produces:
  - `IChatClient ILlmClientFactory.CreateClient(LlmEndpoint endpoint)`
  - `AIAgent IRuntimeAgentFactory.CreateAgent(BotDefinition bot, LlmEndpoint endpoint)`
  - `propose_critical_decision(string title, string rationale, string impact)` wrapped with `ApprovalRequiredAIFunction` when `bot.ApprovalPolicy != ApprovalPolicy.None`.

- [ ] **Step 1: Write failing tests in `tests/MAFBot.Api.Tests/RuntimeAgentFactoryTests.cs`**

Test that `OpenAiCompatibleClientFactory` configures the custom `BaseUrl` and `ModelId`, and `RuntimeAgentFactory` attaches `propose_critical_decision` when `ApprovalPolicy` is `CriticalOnly`/`Always` and omits it when `None`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter RuntimeAgentFactoryTests`
Expected: FAIL.

- [ ] **Step 3: Implement `OpenAiCompatibleClientFactory`, `CriticalDecisionTools`, and `RuntimeAgentFactory`**

Register `ILlmClientFactory` and `IRuntimeAgentFactory` in DI.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter RuntimeAgentFactoryTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/MAFBot.Api/Agents/ src/MAFBot.Api/Program.cs tests/MAFBot.Api.Tests/RuntimeAgentFactoryTests.cs
git commit -m "feat(agents): add generic OpenAI-compatible IChatClient and runtime AIAgent factory"
```

---

### Task 5: Multi-Bot Group Chat Orchestrator & HITL Workflow

**Files:**
- Create: `src/MAFBot.Api/Orchestration/OrchestratorEvents.cs`
- Create: `src/MAFBot.Api/Orchestration/SpeakerSelector.cs`
- Create: `src/MAFBot.Api/Orchestration/IGroupChatOrchestrator.cs`
- Create: `src/MAFBot.Api/Orchestration/GroupChatOrchestrator.cs`
- Create: `src/MAFBot.Api/Orchestration/InMemoryRunRegistry.cs`
- Modify: `src/MAFBot.Api/Program.cs`
- Test: `tests/MAFBot.Api.Tests/GroupChatOrchestratorTests.cs`

**Interfaces:**
- Consumes: `MafBotDbContext`, `IRuntimeAgentFactory`, `ILlmClientFactory`
- Produces:
  - `IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(Guid roomId, string userMessage, CancellationToken ct)`
  - `Task<bool> ResolveApprovalAsync(Guid approvalId, bool approved, string? comment, CancellationToken ct)`
  - `bool CancelRoomRun(Guid roomId)`

- [ ] **Step 1: Write failing tests in `tests/MAFBot.Api.Tests/GroupChatOrchestratorTests.cs`**

Using a fake `IChatClient`:
1. `@mention` in user message selects that bot first.
2. Autonomous turn selection calls `SpeakerSelector`, streams bot response, and stops when orchestrator returns `DONE`.
3. `MaxConsecutiveTurns` (default 6) caps runaway loops even if orchestrator keeps picking bots.
4. Malformed orchestrator output (unknown bot name or markdown noise) gracefully ends the round without throwing.
5. HITL pause (`ApprovalPolicy.Always` or `propose_critical_decision` tool call) creates `PendingApproval` in SQLite, yields `ApprovalRequiredEvent`, and resumes/aborts when `ResolveApprovalAsync` is called.
6. `CancelRoomRun` cancels the active `CancellationToken` immediately.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter GroupChatOrchestratorTests`
Expected: FAIL.

- [ ] **Step 3: Implement `SpeakerSelector`, `InMemoryRunRegistry`, and `GroupChatOrchestrator` using `Microsoft.Agents.AI.Workflows`**

Persist user and bot messages to `ChatMessage` in SQLite as each turn completes.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter GroupChatOrchestratorTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/MAFBot.Api/Orchestration/ src/MAFBot.Api/Program.cs tests/MAFBot.Api.Tests/GroupChatOrchestratorTests.cs
git commit -m "feat(orchestration): implement multi-bot group chat workflow and HITL approvals"
```

---

### Task 6: AG-UI SSE Streaming Endpoint & Approval Resume API

**Files:**
- Create: `src/MAFBot.Api/Endpoints/ChatAguiEndpoints.cs`
- Modify: `src/MAFBot.Api/Program.cs`
- Test: `tests/MAFBot.Api.Tests/ChatAguiEndpointsTests.cs`

**Interfaces:**
- Consumes: `IGroupChatOrchestrator`
- Produces:
  - `POST /api/rooms/{roomId}/chat` (AG-UI SSE stream: `RUN_STARTED`, `TEXT_MESSAGE_START`, `TEXT_MESSAGE_CONTENT`, `TEXT_MESSAGE_END`, `CUSTOM` for `APPROVAL_REQUIRED` / `ORCHESTRATOR_STATUS`, `RUN_FINISHED`, `RUN_ERROR`)
  - `POST /api/rooms/{roomId}/stop`
  - `POST /api/approvals/{approvalId}/resolve`

- [ ] **Step 1: Write failing integration tests in `tests/MAFBot.Api.Tests/ChatAguiEndpointsTests.cs`**

Test SSE stream emits `RUN_STARTED`, bot `TEXT_MESSAGE_*` events, `RUN_FINISHED`; test `RUN_ERROR` when LLM endpoint fails; test `POST /api/rooms/{id}/stop` and `POST /api/approvals/{id}/resolve`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter ChatAguiEndpointsTests`
Expected: FAIL.

- [ ] **Step 3: Implement `ChatAguiEndpoints.cs` and map in `Program.cs` (with CORS for local Vite dev server)**

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter ChatAguiEndpointsTests`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/MAFBot.Api/Endpoints/ChatAguiEndpoints.cs src/MAFBot.Api/Program.cs tests/MAFBot.Api.Tests/ChatAguiEndpointsTests.cs
git commit -m "feat(agui): add AG-UI SSE chat streaming, stop, and approval endpoints"
```

---

### Task 7: React Frontend — Main Chat View

**Files:**
- Create: `src/mafbot-web/src/types/api.ts`
- Create: `src/mafbot-web/src/api/client.ts`
- Create: `src/mafbot-web/src/hooks/useRoomChat.ts`
- Create: `src/mafbot-web/src/components/RoomSidebar.tsx`
- Create: `src/mafbot-web/src/components/ApprovalCard.tsx`
- Create: `src/mafbot-web/src/pages/ChatPage.tsx`
- Modify: `src/mafbot-web/src/App.tsx`
- Test: `src/mafbot-web/src/pages/ChatPage.test.tsx`

**Interfaces:**
- Consumes: `/api/rooms/*`, `/api/bots`, `/api/approvals/{id}/resolve`
- Produces: Main `/` route with room CRUD sidebar, room bot toggles, multi-bot streaming chat, `@mention` autocomplete, Stop button, and inline `ApprovalCard`.

- [ ] **Step 1: Write failing Vitest tests in `src/mafbot-web/src/pages/ChatPage.test.tsx`**

Test rendering seeded rooms and messages, `@mention` suggestion dropdown, rendering a pending `ApprovalCard` loaded from SQLite, and clicking Approve calling `/api/approvals/{id}/resolve`.

- [ ] **Step 2: Run tests to verify they fail**

Run: `pnpm --dir src/mafbot-web test -- --run`
Expected: FAIL.

- [ ] **Step 3: Implement types, API client, `useRoomChat` AG-UI SSE hook, `RoomSidebar`, `ApprovalCard`, `ChatPage`, and routing in `App.tsx`**

- [ ] **Step 4: Run tests and build to verify**

Run: `pnpm --dir src/mafbot-web test -- --run && pnpm --dir src/mafbot-web build`
Expected: PASS.

- [ ] **Step 5: Commit**

```bash
git add src/mafbot-web/
git commit -m "feat(web): implement multi-bot Chat view with AG-UI streaming and HITL cards"
```

---

### Task 8: React Frontend — Settings Section (Bots, LLM Endpoints, Plugins/MCP)

**Files:**
- Create: `src/mafbot-web/src/components/settings/BotsSettingsTab.tsx`
- Create: `src/mafbot-web/src/components/settings/EndpointsSettingsTab.tsx`
- Create: `src/mafbot-web/src/components/settings/PluginsSettingsTab.tsx`
- Create: `src/mafbot-web/src/pages/SettingsPage.tsx`
- Modify: `src/mafbot-web/src/App.tsx`
- Test: `src/mafbot-web/src/pages/SettingsPage.test.tsx`

**Interfaces:**
- Consumes: `/api/bots`, `/api/endpoints`, `/api/plugins`
- Produces: `/settings` route with tabs for Bots (runtime CRUD + `AvatarIcon`/`AvatarColor` picker + `ApprovalPolicy` + endpoint assignment), LLM Endpoints (`freellmapi` config + Discover Models), and Plugins & MCP registry.

- [ ] **Step 1: Write failing Vitest tests in `src/mafbot-web/src/pages/SettingsPage.test.tsx`**

Test creating a new bot via form, updating `freellmapi` endpoint `BaseUrl`, and adding/toggling an entry in Plugins & MCP tab.

- [ ] **Step 2: Run tests to verify they fail**

Run: `pnpm --dir src/mafbot-web test -- --run`
Expected: FAIL.

- [ ] **Step 3: Implement `BotsSettingsTab`, `EndpointsSettingsTab`, `PluginsSettingsTab`, `SettingsPage`, and wire `/settings` route**

- [ ] **Step 4: Run full backend + frontend verification**

Run: `dotnet test && pnpm --dir src/mafbot-web test -- --run && pnpm --dir src/mafbot-web build`
Expected: ALL PASS.

- [ ] **Step 5: Commit**

```bash
git add src/mafbot-web/
git commit -m "feat(web): add Settings section for runtime bots, LLM endpoints, and plugins/MCP"
```
