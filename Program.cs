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
