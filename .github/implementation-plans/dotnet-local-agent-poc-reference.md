# .NET Local AI Agent POC — Implementation Reference & Learning Guide

> **Date:** January 1, 2027  
> **Target Environment:** Windows · .NET 8.0 Console App (`BasicAgentDemo.csproj`) · Local Ollama (`qwen2.5:3b`) · 8 GB RAM  
> **Core Libraries:** `Microsoft.Extensions.AI` (`11.1.0`) · `Microsoft.Extensions.AI.OpenAI` (`11.1.0`)  
> **Status:** Level 1 committed (`cb20d8b`) · Level 2 implemented & built (pending live Ollama verification)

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
| **4. Loop (Runtime)** | Intercepts tool call requests from the LLM, gates risky calls with HITL `[y/n]` approval, runs C# methods, feeds results back, and streams final tokens. | Manual `for`/`while` loop + `ExecuteToolWithHitlAsync(...)` + `GetStreamingResponseAsync(...)` |

### What We Have Built So Far

- **Project scaffold:** .NET 8.0 console app (`BasicAgentDemo.csproj`) with `ImplicitUsings` and `Nullable` enabled, referencing `Microsoft.Extensions.AI` `11.1.0` and `Microsoft.Extensions.AI.OpenAI` `11.1.0`.
- **Ollama client configuration:** OpenAI-compatible client pointed at `http://localhost:11434/v1` with model `qwen2.5:3b`, a 3-minute `NetworkTimeout` (for cold starts), and `ClientRetryPolicy(maxRetries: 0)` to fail fast instead of silently retrying.
- **Explicit manual agent loop (Level 2):** Removed `.UseFunctionInvocation()` so the app directly owns the tool-calling loop, bounded by `maxIterations = 8` to prevent runaway cycles on small local models.
- **Registered mock tools & risk classification:** Safe auto-run tools (`GetWeather`, `GetTodayMeetings`) plus a risky mutating tool (`CancelMeeting`) stored in `toolRegistry` with `riskyTools` marking approval-gated actions.
- **HITL `[y/n]` approval gate:** Prompts with the tool name and JSON-serialized arguments before running risky tools; approved calls invoke `tool.InvokeAsync(...)`, while denied calls return a refusal `FunctionResultContent` so the agent informs the user without retrying.
- **Interactive multi-turn conversation memory:** Outer console REPL (`You: ...`, Enter on first turn runs a built-in demo prompt, `'exit'` quits) maintaining `List<ChatMessage>`, appending one `ChatMessage(ChatRole.Tool, [result])` per `FunctionCallContent` call ID.
- **Streaming output & timing telemetry:** Streams chunks using `GetStreamingResponseAsync(...)` per step, logs first-chunk latency, tool-call count, and total turn time across steps.
- **Tool & runtime error handling:** Wraps individual tool invocations in `try/catch` (returning errors to the LLM via `FunctionResultContent`) and handles `ClientResultException`, `HttpRequestException`, and general `Exception` via `LogException(...)`.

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

This single-file **Level 2** implementation connects to Ollama's OpenAI-compatible endpoint (`http://localhost:11434/v1`), replaces `.UseFunctionInvocation()` with an explicit bounded agent loop, gates risky tool calls behind a `[y/n]` HITL terminal prompt, supports multi-turn interaction, streams responses with step/turn timing telemetry, and logs detailed diagnostics on failure.

```csharp
using System.ClientModel;
using System.ClientModel.Primitives;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;

try
{
    // 1. Connect to local Ollama via OpenAI-compatible endpoint
    const string model = "qwen2.5:3b";
    const int maxIterations = 8;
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

    // 2. Use raw IChatClient WITHOUT UseFunctionInvocation() so we own the agent loop
    IChatClient agent = ollamaClient
        .GetChatClient(model)
        .AsIChatClient();

    // 3. Define C# methods as typed tools with clear descriptions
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

    [Description("Cancels a meeting on the user's calendar. Use only when the user explicitly asks to cancel a meeting.")]
    string CancelMeeting(
        [Description("Exact title of the meeting to cancel")] string meetingTitle,
        [Description("Short reason for cancelling the meeting")] string reason)
    {
        Console.WriteLine($"  [Tool Executed] CancelMeeting('{meetingTitle}', '{reason}')");
        return $"Meeting '{meetingTitle}' has been cancelled. Reason: {reason}.";
    }

    // 4. Register tools & classify risky tools that require HITL [y/n] approval
    AIFunction getWeatherTool = AIFunctionFactory.Create(GetWeather);
    AIFunction getTodayMeetingsTool = AIFunctionFactory.Create(GetTodayMeetings);
    AIFunction cancelMeetingTool = AIFunctionFactory.Create(CancelMeeting);

    Dictionary<string, AIFunction> toolRegistry = new(StringComparer.OrdinalIgnoreCase)
    {
        [getWeatherTool.Name] = getWeatherTool,
        [getTodayMeetingsTool.Name] = getTodayMeetingsTool,
        [cancelMeetingTool.Name] = cancelMeetingTool
    };

    HashSet<string> riskyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        cancelMeetingTool.Name
    };

    var chatOptions = new ChatOptions
    {
        Tools = [.. toolRegistry.Values]
    };

    List<ChatMessage> memory =
    [
        new(
            ChatRole.System,
            "You are a helpful personal assistant. Always check tools before guessing facts. " +
            "If a tool execution is denied by the user, do not retry it automatically and clearly inform the user."
        )
    ];

    Console.WriteLine($"Connected to Ollama ({endpoint}) using model '{model}' (Manual Loop + HITL Gate).");
    Console.WriteLine($"Safe tools (auto-run): {string.Join(", ", toolRegistry.Keys.Where(k => !riskyTools.Contains(k)))}");
    Console.WriteLine($"Risky tools (require [y/n] approval): {string.Join(", ", riskyTools)}");

    bool firstTurn = true;
    const string demoPrompt = "Check my meetings today and the weather in Indore. If it is raining heavily, cancel my outdoor meeting.";

    while (true)
    {
        Console.Write(firstTurn
            ? "\nYou (press Enter for demo prompt, or 'exit' to quit): "
            : "\nYou ('exit' to quit): ");

        string? userInput = Console.ReadLine();
        if (userInput is null || userInput.Equals("exit", StringComparison.OrdinalIgnoreCase))
        {
            break;
        }

        if (string.IsNullOrWhiteSpace(userInput))
        {
            if (firstTurn)
            {
                userInput = demoPrompt;
                Console.WriteLine($"You: {userInput}");
            }
            else
            {
                continue;
            }
        }

        firstTurn = false;
        memory.Add(new(ChatRole.User, userInput));

        var turnStopwatch = Stopwatch.StartNew();
        bool completedTurn = false;

        // 5. Explicit manual agent loop with max-iteration safety guard
        for (int step = 1; step <= maxIterations; step++)
        {
            Console.WriteLine($"\n--- Step {step}/{maxIterations} ---");
            var stepStopwatch = Stopwatch.StartNew();

            List<ChatResponseUpdate> updates = [];
            bool firstUpdate = true;
            bool agentHeaderPrinted = false;

            await foreach (ChatResponseUpdate update in agent.GetStreamingResponseAsync(memory, chatOptions))
            {
                if (firstUpdate)
                {
                    firstUpdate = false;
                    Console.WriteLine($"  [First response chunk received in {stepStopwatch.Elapsed.TotalSeconds:F1}s]");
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

            List<FunctionCallContent> functionCalls = response.Messages
                .SelectMany(m => m.Contents.OfType<FunctionCallContent>())
                .ToList();

            if (functionCalls.Count == 0)
            {
                completedTurn = true;
                Console.WriteLine($"\n\n[Turn completed in {turnStopwatch.Elapsed.TotalSeconds:F1}s across {step} step(s)]");
                break;
            }

            Console.WriteLine($"  [Model requested {functionCalls.Count} tool call(s) in {stepStopwatch.Elapsed.TotalSeconds:F1}s]");

            // 6. Execute approved tool calls and append one Tool message per call ID
            foreach (FunctionCallContent call in functionCalls)
            {
                FunctionResultContent toolResult = await ExecuteToolWithHitlAsync(call, toolRegistry, riskyTools);
                memory.Add(new ChatMessage(ChatRole.Tool, [toolResult]));
            }
        }

        if (!completedTurn)
        {
            Console.WriteLine($"\n[Stopped] Reached max iteration limit ({maxIterations}) without a final response.");
        }
    }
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

static async Task<FunctionResultContent> ExecuteToolWithHitlAsync(
    FunctionCallContent call,
    Dictionary<string, AIFunction> toolRegistry,
    HashSet<string> riskyTools)
{
    string serializedArgs = JsonSerializer.Serialize(call.Arguments);

    if (!toolRegistry.TryGetValue(call.Name, out AIFunction? tool))
    {
        Console.WriteLine($"  [Tool Missing] Unknown tool '{call.Name}'");
        return new FunctionResultContent(call.CallId, $"Error: Tool '{call.Name}' is not registered.");
    }

    if (riskyTools.Contains(call.Name))
    {
        Console.WriteLine($"\n  [HITL Approval Required] Tool: {call.Name}");
        Console.WriteLine($"    Arguments: {serializedArgs}");
        Console.Write("    Allow execution? [y/n]: ");

        string? approval = Console.ReadLine()?.Trim();
        bool approved = string.Equals(approval, "y", StringComparison.OrdinalIgnoreCase)
            || string.Equals(approval, "yes", StringComparison.OrdinalIgnoreCase);

        if (!approved)
        {
            Console.WriteLine($"  [HITL Denied] Skipped '{call.Name}'");
            return new FunctionResultContent(
                call.CallId,
                $"User denied execution of tool '{call.Name}'. Do not assume it succeeded; inform the user."
            );
        }

        Console.WriteLine($"  [HITL Approved] Executing '{call.Name}'...");
    }

    try
    {
        object? result = await tool.InvokeAsync(new AIFunctionArguments(call.Arguments));
        return new FunctionResultContent(call.CallId, result);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"  [Tool Error] {call.Name}: {ex.Message}");
        return new FunctionResultContent(
            call.CallId,
            $"Error executing tool '{call.Name}': {ex.Message}"
        );
    }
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
5. **Manual Loop Inspection & HITL Gate:** After `updates.ToChatResponse()` is appended to `memory`, the app inspects `FunctionCallContent` items. If none exist, the turn ends. Otherwise, each call goes through `ExecuteToolWithHitlAsync(...)`: safe tools (`GetWeather`, `GetTodayMeetings`) execute immediately, while risky tools (`CancelMeeting`) pause for `[y/n]` terminal approval with serialized arguments.
6. **Tool Result Feedback & Error Recovery:** Each outcome (real result, user denial, missing tool, or caught exception) is returned as a `FunctionResultContent` inside its own `ChatMessage(ChatRole.Tool, [toolResult])` and fed back into the next iteration (up to `maxIterations = 8`) until the model streams a final answer.
7. **Diagnostic Error Reporting:** Any API/model, network, or unhandled failure is routed through `LogException(...)`, printing the full `InnerException` chain, stack traces, and HTTP status/response body to `stderr`.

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
| **Level 2 (In Progress — Built)** | Manual Loop & HITL Gate | Replaced `.UseFunctionInvocation()` with a bounded `for` loop (`maxIterations = 8`), added `CancelMeeting` risky tool + `[y/n]` approval gate, interactive multi-turn REPL, per-call `ChatRole.Tool` messages, and tool error recovery (pending live Ollama `[y/n]` run check) |
| **Level 3** | Real Tool Integrations | Replace mocked methods with real HTTP APIs, SQL/Fabric queries, or local document readers |
| **Level 4** | Multi-Node Graph & Persistence | Add `Plan -> Act -> Reflect` state machine, **Redis** turn state, and **PostgreSQL** trace logging |
