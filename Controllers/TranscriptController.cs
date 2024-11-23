using Microsoft.AspNetCore.Mvc;
using Azure.AI.OpenAI;
using Azure;
using System;

namespace plato18api.Controllers;

[ApiController]
[Route("[controller]")]
public class TranscriptController : ControllerBase
{
    private readonly ILogger<TranscriptController> _logger;

    public TranscriptController(ILogger<TranscriptController> logger)
    {
        _logger = logger;
    }

    [HttpGet("GetTranscript")]
    public async Task<string> CallOpenApi([FromQuery] string query)
    {
        string endpoint = "https://openai-plato.openai.azure.com"; // Replace with your endpoint
        string apiKey = "Replace with OpenAI Key"; // Replace with your API key

        // Initialize the client
        var client = new OpenAIClient(new Uri(endpoint), new AzureKeyCredential(apiKey));

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 1000
        };
        var topic = query;

        // Add messages to the ChatCompletionsOptions
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a teacher who uses a creative lesson combining images, videos and text to teach about any topic."));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User, 
        $@"
        give me a lesson transcript for the topic {topic} including images and YouTube videos strictly similar to the below json template.If you want to show images, please only give super specific prompt for image search in Google search api, I will use the prompt separately to call search api. Also, make sure the videos are exactly to teach this particular topic too.
        [
        {{ ""text"": ""Click Start"", ""module"": ""start"" }},
        {{ ""text"": ""Today, we are learning about the Pythagoras theorem."", ""module"": ""avatar"" }},
        {{ ""text"": ""How was the Pythagoras theorem lesson."", ""module"": ""avatar"" }},
        {{ ""text"": ""Here is a visual proof of the Pythagoras theorem."", ""module"": ""image"", ""url"": ""Pythagoras Theorem Proof images"" }},
        {{ ""text"": ""Watch this video to see a practical application."", ""module"": ""video"", ""url"": ""https://youtube.com/embed/vbG_YBTiN38"" }},
        {{ ""text"": ""Thank you for watching."", ""module"": ""end"" }}
        ]
        "));
        // chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.Assistant, "Arrr! Of course, me hearty! What can I do for ye?"));
        // chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User, "What's the best way to train a parrot?"));

    // Get chat completions

        // Get chat completions
        var response = await client.GetChatCompletionsAsync("gpt-4o", chatCompletionsOptions);

        // Return the response
        var reply = response.Value.Choices.First().Message.Content;
        return reply;
    }

    [HttpGet("GetImage")]
    public async Task<List<string>> CallGoogleImageSearch([FromQuery] string imageQuery)
    {
        var searchId = "24800e614696a4595";
        var apiKey = "Replace with Search Key";

        string baseUrl = "https://www.googleapis.com/customsearch/v1";
        string requestUrl = $"{baseUrl}?key={apiKey}&cx={searchId}&q={imageQuery}&searchType=image";

        using HttpClient client = new();
        var response = await client.GetFromJsonAsync<GoogleSearchResponse>(requestUrl);

        var count = 0;
        if (response?.Items != null)
        {
            List<string> urls = new();
            foreach (var item in response.Items)
            {
                urls.Add(item.Link); // Add the image URL to the list
                count = count+1;
                if(count==2){
                    //adding only 2 images
                    break;
                }
            }
            return urls;
        }

        return new List<string>();
    }
}

// Models for deserializing the API response
public class GoogleSearchResponse
{
    public List<SearchItem> Items { get; set; }
}

public class SearchItem
{
    public string Link { get; set; } // The URL of the image
}
