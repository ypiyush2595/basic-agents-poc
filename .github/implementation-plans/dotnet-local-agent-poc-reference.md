# .NET Local AI Agent POC — Implementation Reference & Learning Guide

> **Date:** January 1, 2027  
> **Target Environment:** Windows · .NET 8.0 Console App (`BasicAgentDemo.csproj`) · Local Ollama (`qwen2.5:3b`) · 8 GB RAM  
> **Core Libraries:** `Microsoft.Extensions.AI` (`11.1.0`) · `Microsoft.Extensions.AI.OpenAI` (`11.1.0`)  
> **Status:** Level 1 complete (committed in `cb20d8b`)

---

## 1. Objective & Architecture Overview

This document serves as a hands-on implementation reference for building a local AI Agent in **.NET** from scratch without paid cloud APIs.

An **AI Agent** is an LLM wrapped in an execution loop that can inspect registered C# methods (**Tools**), decide which ones to call with extracted arguments, read their return values, and synthesize a final answer.

### Core Building Blocks

| Building Block | Responsibility | .NET Implementation |
| :--- | :--- | :--- |
| **1. Brain (LLM)** | Reasons over user prompts, selects tools, extracts arguments, and synthesizes answers. | `IChatClient` connected to local Ollama (`qwen2.5:3b`) |
| **2. Hands (Tools)** | Typed C# functions exposed to the LLM via JSON Schema and `[Description]` attributes. | `AIFunctionFactory.Create(...)` |
| **3. Memory (History)** | Maintains multi-turn context (`System`, `User`, `Assistant`, `ToolResult`). | `List<ChatMessage>` |
| **4. Loop (Runtime)** | Intercepts tool call requests from the LLM, runs C# methods, feeds results back, and streams final tokens. | `.UseFunctionInvocation()` + `GetStreamingResponseAsync(...)` |

### What We Have Built So Far

- **Project scaffold:** .NET 8.0 console app (`BasicAgentDemo.csproj`) with `ImplicitUsings` and `Nullable` enabled, referencing `Microsoft.Extensions.AI` `11.1.0` and `Microsoft.Extensions.AI.OpenAI` `11.1.0`.
- **Ollama client configuration:** OpenAI-compatible client pointed at `http://localhost:11434/v1` with model `qwen2.5:3b`, a 3-minute `NetworkTimeout` (for cold starts), and `ClientRetryPolicy(maxRetries: 0)` to fail fast instead of silently retrying.
- **Automatic tool-calling loop:** `IChatClient` wrapped with `.AsBuilder().UseFunctionInvocation().Build()`.
- **Registered mock tools:** `GetWeather(string city)` and `GetTodayMeetings()` exposed via `AIFunctionFactory.Create(...)` with `[Description]` metadata and execution console logs.
- **Conversation memory:** `List<ChatMessage>` seeded with a system prompt and a multi-part user query; full streamed response is reconstructed via `updates.ToChatResponse()` and appended back to `memory`.
- **Streaming output & timing telemetry:** Streams chunks using `GetStreamingResponseAsync(...)`, logs first-chunk latency (`Stopwatch`), prints the `Agent: ` header only when the first non-empty text token arrives, and reports total completion time.
- **Structured error handling:** Handles `ClientResultException` (logs HTTP status and raw response body), `HttpRequestException` (logs HTTP status code), and general `Exception` via a `LogException` helper that walks the full `InnerException` chain and stack traces.

---

## 2. Hardware & Local Model Sizing (8 GB RAM Optimization)

Running local LLMs requires fitting the model weights into available system RAM/VRAM alongside Windows and your IDE:

* **`llama3.1:8b` (~4.9 GB):** Causes heavy disk paging/swapping on an 8 GB RAM machine, leading to apparent terminal hangs.
* **`qwen2.5:3b` (~1.9 GB):** Fits cleanly inside free RAM on an 8 GB system while maintaining reliable JSON tool-calling support.

### Useful Ollama CLI Diagnostics

| Command | Purpose |
| :--- | :--- |
| `ollama list` | Lists all models downloaded to local disk (`C:\Users\<User>\.ollama\models`). |
| `ollama ps` | Shows models **currently loaded in RAM** (unloads automatically after 5 mins idle). |
| `ollama pull qwen2.5:3b` | Downloads the 3B parameter Qwen 2.5 model. |
| `ollama rm llama3.1:8b` | Deletes unused larger models to reclaim disk space. |

> **Storage Location on Windows:**  
> Model weights (`blobs\`) and tag metadata (`manifests\`) are stored in `%USERPROFILE%\.ollama\models` by default (customizable via the `OLLAMA_MODELS` environment variable).

---

## 3. Step-by-Step Setup Commands (PowerShell)

### Step 1: Pull Lightweight Tool-Capable Model
```powershell
ollama pull qwen2.5:3b
```

### Step 2: Scaffold .NET Console Project & NuGet Packages
```powershell
mkdir BasicAgentDemo
cd BasicAgentDemo
dotnet new console
dotnet add package Microsoft.Extensions.AI
dotnet add package Microsoft.Extensions.AI.OpenAI
```

### Step 3: Run the Application
```powershell
dotnet run
```

---

## 4. Reference Implementation (`Program.cs`)

This single-file implementation connects to Ollama's OpenAI-compatible endpoint (`http://localhost:11434/v1`), configures a 3-minute `NetworkTimeout` with zero retries, registers two typed C# tools, streams responses with latency telemetry, and logs detailed diagnostics on failure.

```csharp
using System.ComponentModel;
using Microsoft.Extensions.AI;
using OpenAI;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;

try
{
    // 1. Connect to local Ollama via OpenAI-compatible endpoint
    const string model = "qwen2.5:3b";
    var endpoint = new Uri("http://localhost:11434/v1");
    var ollamaClient = new OpenAIClient(
        new ApiKeyCredential("ollama"), // Dummy key required by SDK
        new OpenAIClientOptions
        {
            Endpoint = endpoint,
            NetworkTimeout = TimeSpan.FromMinutes(3),
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0)
        }
    );

    // 2. Wrap IChatClient with automatic tool-calling loop
    IChatClient agent = ollamaClient
        .GetChatClient(model)
        .AsIChatClient()
        .AsBuilder()
        .UseFunctionInvocation() // <-- This turns a plain LLM into an Agent loop
        .Build();

    // 3. Define C# methods as typed tools with descriptions
    [Description("Gets the current weather for a given city.")]
    string GetWeather([Description("City name, e.g., Indore or Mumbai")] string city)
    {
        Console.WriteLine($"  [Tool Executed] GetWeather('{city}')");
        return city.Equals("Indore", StringComparison.OrdinalIgnoreCase)
            ? "24°C, Heavy Rain, Humidity 88%"
            : "31°C, Clear Sky";
    }

    [Description("Checks the user's calendar for meetings today.")]
    string GetTodayMeetings()
    {
        Console.WriteLine("  [Tool Executed] GetTodayMeetings()");
        return "2:00 PM - Client Site Visit (Outdoor), 5:00 PM - Architecture Sync (Online)";
    }

    // 4. Register tools & maintain conversation memory
    var chatOptions = new ChatOptions
    {
        Tools =
        [
            AIFunctionFactory.Create(GetWeather),
            AIFunctionFactory.Create(GetTodayMeetings)
        ]
    };

    List<ChatMessage> memory =
    [
        new(ChatRole.System, "You are a helpful personal assistant. Always check tools before guessing facts.")
    ];

    // 5. Run the agent with streaming output so tokens appear as they are generated
    memory.Add(new(ChatRole.User, "Check my meetings today and the weather in Indore. Do I need an umbrella?"));

    Console.WriteLine($"Connecting to Ollama ({endpoint}) using model '{model}'...");
    Console.WriteLine("Sending request (waiting for first token / tool call)...");
    var stopwatch = Stopwatch.StartNew();

    List<ChatResponseUpdate> updates = [];
    bool firstUpdate = true;
    bool agentHeaderPrinted = false;
    await foreach (ChatResponseUpdate update in agent.GetStreamingResponseAsync(memory, chatOptions))
    {
        if (firstUpdate)
        {
            firstUpdate = false;
            Console.WriteLine($"  [First response chunk received in {stopwatch.Elapsed.TotalSeconds:F1}s]");
        }

        if (!string.IsNullOrEmpty(update.Text))
        {
            if (!agentHeaderPrinted)
            {
                agentHeaderPrinted = true;
                Console.Write("\nAgent: ");
            }
            Console.Write(update.Text);
        }

        updates.Add(update);
    }

    ChatResponse response = updates.ToChatResponse();
    memory.AddMessages(response);

    Console.WriteLine($"\n\n[Completed in {stopwatch.Elapsed.TotalSeconds:F1}s]");
}
catch (ClientResultException ex)
{
    LogException("ClientResultException (API/Model error)", ex);
    Console.Error.WriteLine($"HTTP Status: {ex.Status}");
    var rawResponse = ex.GetRawResponse();
    if (rawResponse is not null)
    {
        Console.Error.WriteLine($"Response Body: {rawResponse.Content}");
    }
}
catch (HttpRequestException ex)
{
    LogException("HttpRequestException (Network/Connection error)", ex);
    Console.Error.WriteLine($"HTTP Status: {ex.StatusCode}");
}
catch (Exception ex)
{
    LogException("Unhandled Exception", ex);
}

static void LogException(string category, Exception ex)
{
    Console.Error.WriteLine($"\n=== {category} ===");
    int depth = 0;
    Exception? current = ex;
    while (current is not null)
    {
        string prefix = depth == 0 ? "Exception" : $"InnerException[{depth}]";
        Console.Error.WriteLine($"{prefix}: {current.GetType().FullName}");
        Console.Error.WriteLine($"Message: {current.Message}");
        Console.Error.WriteLine($"StackTrace:\n{current.StackTrace}");
        current = current.InnerException;
        depth++;
    }
}
```

### Project File (`BasicAgentDemo.csproj`)

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.Extensions.AI" Version="11.1.0" />
    <PackageReference Include="Microsoft.Extensions.AI.OpenAI" Version="11.1.0" />
  </ItemGroup>

</Project>
```

---

## 5. How the Agent Runtime Executes (Behind the Scenes)

Even though the tool return values are mocked for POC testing, the agent's decision-making is completely dynamic:

1. **Client Resilience Settings:** `OpenAIClientOptions` sets `NetworkTimeout` to 3 minutes (accommodating model cold load into RAM) and `RetryPolicy` to `maxRetries: 0` so failures surface immediately.
2. **Intent Decomposition:** The model determines it cannot answer the user's prompt from static training weights alone.
3. **Autonomous Tool Selection:** Without being explicitly told the function names in the user prompt, the LLM reads `[Description]` metadata and chooses to invoke both `GetTodayMeetings()` and `GetWeather(city)`.
4. **Argument Extraction:** The LLM extracts `"Indore"` from natural language and passes it as a typed JSON argument to `GetWeather`.
5. **Cross-Source Synthesis & Streaming:** `Microsoft.Extensions.AI` executes the C# methods, appends tool outputs to the conversation, and invokes the LLM again. `GetStreamingResponseAsync` streams tokens as they are generated, printing first-chunk latency immediately, deferring the `Agent: ` header until text arrives, and finally calling `updates.ToChatResponse()` to persist the full reply into `memory`.
6. **Diagnostic Error Reporting:** Any API/model, network, or unhandled failure is routed through `LogException(...)`, printing the full `InnerException` chain, stack traces, and HTTP status/response body to `stderr`.

---

## 6. Git History & Commit Convention

**Completed commit:**
- `cb20d8b` — `feat(poc): initialize .NET local AI agent with Ollama and tool calling`

**Commit template for future milestones:**

```bash
git add .
git commit -m "feat(poc): initialize .NET local AI agent with Ollama and tool calling" \
  -m "- Scaffold .NET 8 console app using Microsoft.Extensions.AI (11.1.0) and OpenAI SDK" \
  -m "- Configure local Ollama endpoint (http://localhost:11434/v1) with qwen2.5:3b" \
  -m "- Set 3-minute NetworkTimeout and ClientRetryPolicy(maxRetries: 0)" \
  -m "- Enable automatic tool-calling loop via UseFunctionInvocation()" \
  -m "- Register typed GetWeather and GetTodayMeetings tools" \
  -m "- Stream responses with first-chunk and total latency timing" \
  -m "- Add structured exception logging for API, HTTP, and unhandled errors"
```

---

## 7. Next Steps Roadmap (Toward Full Orchestration)

| Level | Milestone | Key Upgrade |
| :--- | :--- | :--- |
| **Level 1 (Done)** | Basic Single-Turn Streaming Agent | `IChatClient` + `.UseFunctionInvocation()` + mocked tools + streaming output, `NetworkTimeout`/`RetryPolicy`, timing telemetry, and structured error logging |
| **Level 2** | Manual Loop & HITL Gate | Replace `.UseFunctionInvocation()` with a manual `while` loop + `[y/n]` terminal approval before running risky tools |
| **Level 3** | Real Tool Integrations | Replace mocked methods with real HTTP APIs, SQL/Fabric queries, or local document readers |
| **Level 4** | Multi-Node Graph & Persistence | Add `Plan -> Act -> Reflect` state machine, **Redis** turn state, and **PostgreSQL** trace logging |
