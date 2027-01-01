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
