using Microsoft.AspNetCore.Mvc;
using Azure.AI.OpenAI;
using Azure;
using System;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text;
using System.Diagnostics;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;
using System.ComponentModel;
using System.Net;
using Swashbuckle.AspNetCore.SwaggerUI;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Azure.Cosmos;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using System.IdentityModel.Tokens.Jwt;
using System.Text.Json.Serialization;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Plato18Api.Configs; 
using Qdrant.Client;
using Qdrant.Client.Grpc;
//using plato18api.MemoryModels; ELO
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
//using plato18api.Core.Vector; ELO


namespace plato18api.Controllers;

[ApiController]
[Route("[controller]")]
public class TranscriptController : ControllerBase
{
    private readonly ILogger<TranscriptController> _logger;
    private readonly BlobServiceClient _blobServiceClient;
    private readonly string _containerName;
    private readonly OpenAIClient _openAiClient;
    private readonly SecretClient _kvClient;
    private readonly CosmosClient _cosmosClient;
    private readonly SecretsConfig _secretsConfig;
    private readonly string _qdrantKey;
    private readonly string _qdrantEndpoint;
    private readonly Microsoft.Azure.Cosmos.Container _container;
    private readonly string Collection = "pdf_chunks";
    private readonly string ConceptsCollection = "concepts";
    private readonly int TopK = 6;
    private readonly string _embDeploy = "text-embedding-ada-002";
    private readonly QdrantClient _qdrant;
    private readonly Microsoft.Azure.Cosmos.Container _usersContainer;
    private readonly Microsoft.Azure.Cosmos.Container _requestsContainer;
    private readonly string _supermemoryApiKey;
    private readonly MathLessonOrchestrator _mathOrchestrator;

    private readonly List<string> _whitelistedEmails = new()
    {
        "girinath19@gmail.com",
        "gargi1898@gmail.com",
        "singhgurasheesh@gmail.com",
        "skjain8896@gmail.com"
    };

    public TranscriptController(ILogger<TranscriptController> logger, BlobServiceClient blobServiceClient, CosmosClient cosmosClient, OpenAIClient openAIClient, SecretsConfig secretsConfig)
    {
        _logger = logger;
        _blobServiceClient = blobServiceClient;
        _containerName = "manim";
        _cosmosClient = cosmosClient;
        _container = _cosmosClient.GetContainer("plato", "history");
        _usersContainer = _cosmosClient.GetContainer("plato", "users");
        _requestsContainer = _cosmosClient.GetContainer("plato", "requests");
        var keyVaultUrl = "https://kv-plato-ai.vault.azure.net/";
        _kvClient = new SecretClient(new Uri(keyVaultUrl), new DefaultAzureCredential());
        _openAiClient = openAIClient;
        _secretsConfig = secretsConfig;
        _supermemoryApiKey = secretsConfig.SupermemoryApiKey;
        _mathOrchestrator = new MathLessonOrchestrator(openAIClient, secretsConfig.FalAiKey);
        _qdrantKey = "";
        _qdrantEndpoint = "feda3c63-0619-4c18-8400-36a18ad1a127.europe-west3-0.gcp.cloud.qdrant.io";
        var restUri = new UriBuilder(_qdrantEndpoint) { Port = 6334 }.Uri.ToString();
        //_qdrant = string.IsNullOrEmpty(_qdrantKey) ? new QdrantClient(restUri) : new QdrantClient(_qdrantEndpoint, apiKey: _qdrantKey, https:true, port: 6334);
    }

    private async Task<string> getContextFromVectorDB(string query)
    {
        // ---- Your question is already available here ----
        string question = query;

        // Embed the question
        var qEmbRes = await _openAiClient.GetEmbeddingsAsync(_embDeploy, new EmbeddingsOptions(question));
        var qVec = qEmbRes.Value.Data[0].Embedding.ToArray();

        // Vector search
        var search = await _qdrant.SearchAsync(
            Collection,
            vector: qVec,
            limit: (ulong)TopK
            //WithPayloadSelector: true
        );

        // Build grounded prompt
        string Pack(ScoredPoint sp)
        {
            var p = sp.Payload;
            var text = p["text"].StringValue;
            var ps = p["pageStart"].IntegerValue;
            var pe = p["pageEnd"].IntegerValue;
            return $"[ChunkId: {sp.Id}] (pages {ps}-{pe})\n{text}";
        }
        var context = string.Join("\n\n---\n\n", search.Select(Pack));
        return context;
    }
    
    static ulong ToU64Id(string s)
    {
        const ulong FNV_OFFSET = 14695981039346656037UL;
        const ulong FNV_PRIME  = 1099511628211UL;
        ulong hash = FNV_OFFSET;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(s))
        {
            hash ^= b;
            hash *= FNV_PRIME;
        }
        return hash;
    }

    private async Task loadEmbeddingsAsync()
    {
        // ---- Paths ----
        var chunksJsonlPath = Path.Combine("data", "chunks.jsonl");
        var chunksPathPoliticsNCERT = "/Users/girinathravichandran/Desktop/stealth/code/plato18/content/chunks/politics/class12.jsonl";

        // ---- Ensure collection exists with correct dimension ----
        // We’ll ask AOAI for a test embedding to learn the vector dimension once.
        int embeddingDim = await GetEmbeddingDimAsync(_openAiClient, _embDeploy);

        // Create the collection if missing
        await EnsureCollectionAsync(_qdrant, Collection, embeddingDim);

        // One-time indexing if empty
        if (await IsCollectionEmptyAsync(_qdrant, Collection))
        {
            Console.WriteLine("Indexing chunks into Qdrant (one-time)...");
            var chunks = ReadJsonlChunks(chunksPathPoliticsNCERT);
            const int batch = 64;

            for (int i = 0; i < chunks.Count; i += batch)
            {
                var slice = chunks.GetRange(i, Math.Min(batch, chunks.Count - i));
                var texts = slice.ConvertAll(c => c.Text);

                // Azure OpenAI embeddings (batch)
                var embReq = new EmbeddingsOptions(texts);
                var embRes = await _openAiClient.GetEmbeddingsAsync(_embDeploy, embReq);
                var points = new List<PointStruct>(slice.Count);

                for (int j = 0; j < slice.Count; j++)
                {
                    var vec = embRes.Value.Data[j].Embedding.ToArray(); // ReadOnlyMemory<float> -> float[]
                    var vector = new Vector();
                    vector.Data.AddRange(vec);   // vec is float[]

                    var vectors = new Vectors { Vector = vector };
                    points.Add(new PointStruct
                    {
                        Id = new PointId { Num = ToU64Id(slice[j].Id) },
                        Vectors = vectors,
                        Payload =
                        {
                            ["id_raw"]    = slice[j].Id, 
                            ["text"] = slice[j].Text,
                            ["pageStart"] = slice[j].PageStart,
                            ["pageEnd"] = slice[j].PageEnd
                        }
                    });
                }

                await _qdrant.UpsertAsync(Collection, points);
                Console.WriteLine($"Upserted {i + points.Count}/{chunks.Count}");
            }
            Console.WriteLine("Indexing complete.");
        }
    }

    private async Task<string> GetImageDescriptionOpenAI(string prompt, string imgUrl)
    {
        using var client = new HttpClient();
        string openAiApiKey = _secretsConfig.OpenAIKey;

        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {openAiApiKey}");

        var requestBody = new
        {
            model = "gpt-4o-mini",
            messages = new object[]
            {
                new { role = "system", content = "You are a helpful assistant who can understand images and enhance captions for a lesson." },
                new { role = "user", content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = imgUrl, detail = "low" } }
                    }
                }
            },
            max_tokens = 100
        };
        var OpenAiBaseUrl = "https://api.openai.com/v1/chat/completions";
        string json = JsonSerializer.Serialize(requestBody);
        var response = await client.PostAsync(OpenAiBaseUrl, new StringContent(json, Encoding.UTF8, "application/json"));

        string responseString = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(responseString);
        return doc.RootElement
          .GetProperty("choices")[0]
          .GetProperty("message")
          .GetProperty("content")
          .GetString() ?? "";
    }

    private void isUserAnAllowedTester()
    {
        //remove below
        return;
        var email = User.Claims.FirstOrDefault(c => c.Type == "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")?.Value;

        Console.WriteLine(email);

        if (email == null || !_whitelistedEmails.Contains(email))
        {
            throw new UnauthorizedAccessException("Access Denied");
        }

        return;
    }

    private static string ToContainerTag(string userId)
    {
        return Regex.Replace(userId, "[^a-zA-Z0-9_:\\-]", "_");
    }

    private async Task SaveToSupermemory(string userId, string content, string topic)
    {
        if (string.IsNullOrEmpty(_supermemoryApiKey))
        {
            Console.WriteLine("[Supermemory] SKIP save — API key not set");
            return;
        }
        using HttpClient http = new HttpClient();
        http.DefaultRequestHeaders.Add("Authorization", $"Bearer {_supermemoryApiKey}");
        var body = new
        {
            containerTag = ToContainerTag(userId),
            memories = new[]
            {
                new
                {
                    content = content,
                    metadata = new { topic = topic, date = DateTime.UtcNow.ToString("yyyy-MM-dd") }
                }
            }
        };
        string json = JsonSerializer.Serialize(body);
        Console.WriteLine($"[Supermemory] Saving memory for userId={userId}, containerTag={ToContainerTag(userId)}, topic={topic}");
        Console.WriteLine("[Supermemory] Memory content:\n" + content);
        var response = await http.PostAsync("https://api.supermemory.ai/v4/memories",
            new StringContent(json, Encoding.UTF8, "application/json"));
        string responseBody = await response.Content.ReadAsStringAsync();
        if (response.IsSuccessStatusCode)
            Console.WriteLine($"[Supermemory] Save SUCCESS ({(int)response.StatusCode}): {responseBody}");
        else
            Console.WriteLine($"[Supermemory] Save FAILED ({(int)response.StatusCode}): {responseBody}");
    }

    private async Task<string> SearchSupermemory(string userId, string query)
    {
        if (string.IsNullOrEmpty(_supermemoryApiKey))
        {
            Console.WriteLine("[Supermemory] SKIP search — API key not set");
            return "";
        }
        using HttpClient http = new HttpClient();
        http.DefaultRequestHeaders.Add("Authorization", $"Bearer {_supermemoryApiKey}");
        var body = new { q = query, containerTag = ToContainerTag(userId), threshold = 0.5, searchMode = "hybrid", limit = 10 };
        string json = JsonSerializer.Serialize(body);
        Console.WriteLine($"[Supermemory] Searching for userId={userId}, containerTag={ToContainerTag(userId)}, query={query}");
        var response = await http.PostAsync("https://api.supermemory.ai/v4/search",
            new StringContent(json, Encoding.UTF8, "application/json"));
        string text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Console.WriteLine($"[Supermemory] Search FAILED ({(int)response.StatusCode}): {text}");
            return "";
        }
        Console.WriteLine($"[Supermemory] Search SUCCESS ({(int)response.StatusCode}): {text}");
        using var doc = JsonDocument.Parse(text);
        var sb = new System.Text.StringBuilder();
        if (doc.RootElement.TryGetProperty("results", out var results))
        {
            int count = 0;
            foreach (var item in results.EnumerateArray())
            {
                if (count >= 5) break;
                if (item.TryGetProperty("memory", out var mem))
                    sb.AppendLine($"- {mem.GetString()}");
                count++;
            }
        }
        string context = sb.ToString();
        Console.WriteLine("[Supermemory] Extracted learner context:\n" + (string.IsNullOrEmpty(context) ? "(none)" : context));
        return context;
    }

    //modern looking dark coloured simple background image for a virtual classroom to give it a vibe like that of a planetoreum on the topic - Pythagoras theorem
    [HttpGet("GetTranscript")]
    public async Task<string> CallOpenApi([FromQuery] string query, [FromQuery] string userId = "")
    {
        isUserAnAllowedTester();

        string priorContext = "";
        if (!string.IsNullOrEmpty(userId))
            priorContext = await SearchSupermemory(userId, query);

        var (isMath, gradeBand) = await ClassifyIntentAsync(query);

        if (isMath)
            return await _mathOrchestrator.GenerateLessonWithSketchesAsync(query, gradeBand, priorContext);
        else
            return await GetGeneralTranscriptAsync(query, priorContext);
    }

    private async Task<(bool isMath, string gradeBand)> ClassifyIntentAsync(string query)
    {
        var opts = new ChatCompletionsOptions { Temperature = 0f, MaxTokens = 40 };
        opts.Messages.Add(new ChatMessage(ChatRole.System,
            "You classify student lesson queries. Respond with JSON only, no markdown fences: {\"isMath\": true/false, \"gradeBand\": \"1-2\" or \"3-5\" or \"6-8\" or \"9-10\" or \"\"}. isMath is true only if the query is a school mathematics topic (arithmetic, number, algebra, geometry, fractions, statistics, trigonometry, mensuration, etc). gradeBand is the most likely class/grade range based on difficulty, or empty string if not math."));
        opts.Messages.Add(new ChatMessage(ChatRole.User, query));
        try
        {
            var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", opts);
            var reply = Regex.Replace(response.Value.Choices.First().Message.Content.Trim(), @"^```[a-z]*\s*|\s*```$", "");
            var json = JsonNode.Parse(reply);
            bool isMath = json?["isMath"]?.GetValue<bool>() ?? false;
            string gradeBand = json?["gradeBand"]?.GetValue<string>() ?? "";
            return (isMath, gradeBand);
        }
        catch
        {
            return (false, "");
        }
    }

    private async Task<string> GetMathTranscriptAsync(string query, string gradeBand, string priorContext)
    {
        string availableSketches = gradeBand switch
        {
            "1-2"  => "countingObjects, tenFrame, numberLine, shapeSet",
            "3-5"  => "numberLine, fractionBar, arrayGrid, placeValueBlocks, barChart, shapeSet, polygonDiagram, triangle, circleSketch",
            "6-8"  => "numberLine, balanceScale, ratioBar, doubleNumberLine, angleDiagram, coordinatePlane, rightTriangle, triangle, polygonDiagram, circleSketch",
            "9-10" => "rightTriangle, triangle, coordinatePlane, balanceScale, angleDiagram, polygonDiagram, circleSketch",
            _      => "numberLine, balanceScale, rightTriangle, triangle, fractionBar, arrayGrid, coordinatePlane, angleDiagram, polygonDiagram, circleSketch"
        };

        var opts = new ChatCompletionsOptions { Temperature = 0.001f, MaxTokens = 5000 };

        string systemPrompt = "You are a specialist mathematics teacher for Classes 1-10. You teach exclusively through structured diagrams, step-by-step reasoning, and interactive checkpoints. You produce JSON lesson transcripts only. You never explain passively — every lesson builds a worked example with the student, one reasoning step at a time, using visual diagrams.";
        if (!string.IsNullOrEmpty(priorContext))
        {
            systemPrompt += "\n\n[Prior learning context for this student]\n" + priorContext
                + "\nBuild on what the student already knows. Briefly acknowledge prior knowledge at the start if relevant. Do not force a connection if unrelated.";
        }
        opts.Messages.Add(new ChatMessage(ChatRole.System, systemPrompt));

        string userMessage =
            "Generate a math lesson transcript for the topic: " + query + "\n"
            + "Grade band: " + (string.IsNullOrEmpty(gradeBand) ? "determine from topic" : gradeBand) + "\n\n"
            + "=== AVAILABLE SKETCH TYPES ===\n"
            + "Only use these sketchType values: " + availableSketches + "\n"
            + "Never use any other sketchType. Never generate React or SVG code inside any block.\n\n"
            + "=== DATA SCHEMAS (fill the relevant fields for each sketchType) ===\n"
            + "countingObjects  : { objects: N, groups: [{count, color?, label?}]?, highlightObjectIds: [1-based-indices]? }\n"
            + "tenFrame         : { totalCells: 10, filledCells: N, highlightCells: [1-based-indices]?, label: \"...\"? }\n"
            + "numberLine       : { min: N, max: N, tickStep: N, points: [{value, label}]?, arrows: [{from, to, label}]? }\n"
            + "fractionBar      : { numerator: N, denominator: N, label: \"...\"?, compareBar: {numerator, denominator, label}? }\n"
            + "arrayGrid        : { rows: N, columns: N, rowLabel: \"...\"?, columnLabel: \"...\"?, cellLabelMode: \"none\" }\n"
            + "placeValueBlocks : { hundreds: N?, tens: N?, ones: N?, label: \"...\"? }\n"
            + "balanceScale     : { left: [{label, type: \"variable\"|\"number\"}], right: [{label, type}] }\n"
            + "ratioBar         : { leftLabel: \"...\", rightLabel: \"...\", leftValue: N, rightValue: N, unit: \"...\"? }\n"
            + "doubleNumberLine : { topLabel: \"...\", bottomLabel: \"...\", topTicks: [N,...], bottomTicks: [N,...], highlightPair: [topIdx,bottomIdx]? }\n"
            + "angleDiagram     : { vertex: \"O\", rays: [{id, angle: degrees_from_right, label}], angles: [{id, from, to, label}] }\n"
            + "coordinatePlane  : { xRange: [min,max], yRange: [min,max], points: [{x,y,label}]?, line: {equation,throughPoints:[[x1,y1],[x2,y2]]}?, circle: {cx,cy,r,color?}? }\n"
            + "  coordinatePlane throughPoints MUST use array format [[x1,y1],[x2,y2]], NOT object format.\n"
            + "  To show a circle on a coordinate plane (e.g. centre O, edge point A), use the circle field: circle:{cx:5,cy:5,r:3}.\n"
            + "  revealOrder for coordinatePlane: [\"axes\",\"points\",\"line\",\"circle\"] — circle always comes after points.\n"
            + "rightTriangle    : { points: {A:[x,y],B:[x,y],C:[x,y]}, labels: {AB,AC,BC,angleA?}, showRightAngle: true }\n"
            + "triangle         : { points: {A:[x,y],B:[x,y],C:[x,y]}, labels: {AB?,BC?,CA?}, angles: {A?,B?,C?}, rightAngleAt: \"A\"|\"B\"|\"C\"|null, showArcAt: [\"A\",\"B\",\"C\"], triangleType: \"equilateral\"|\"isosceles\"|\"scalene\"|null, hideSides: bool?, constructions: [{type:\"altitude\"|\"median\", from:\"A\"|\"B\"|\"C\", label?:\"h\", color?:\"#hex\"}]? }\n"
            + "polygonDiagram   : { shape: \"square\"|\"rectangle\"|\"triangle\"|\"pentagon\"|\"hexagon\"|\"rhombus\"|\"parallelogram\"|\"trapezoid\"|\"octagon\", width: N?, height: N?, labels: [sideLabel,...], angleLabels: [angleLabel,...], showArea: bool, fillColor: \"#hex\", perimeter: \"...\"? }\n"
            + "shapeSet         : { shapes: [\"circle\",\"square\",\"triangle\",...], labels: [\"...\",...], highlightShape: \"shapeName\"? }\n"
            + "barChart         : { categories: [\"...\"], values: [N,...], yMax: N?, label: \"...\"? }\n"
            + "circleSketch     : ALL fields are opt-in — omit any field and it will not render.\n"
            + "  { radius: N, fillColor: \"#hex\"?, strokeColor: \"#hex\"?,\n"
            + "    showCenter: bool?,  centerLabel: \"O\"?,\n"
            + "    radii: [{angle: degrees, label: \"r\"?}]?,\n"
            + "    showDiameter: bool?, diameterLabel: \"d\"?,\n"
            + "    sector: { startAngle: degrees, endAngle: degrees, fillColor: \"#hex\"?, showAngleArc: bool?, angleLabel: \"60 degrees\"? }?,\n"
            + "    arc: { startAngle: degrees, endAngle: degrees, color: \"#hex\"?, label: \"arc\"? }?,\n"
            + "    label: \"...\"? }\n"
            + "  All angles are degrees measured counter-clockwise from right (3 o'clock). 0=right, 90=top, 180=left, 270=bottom.\n"
            + "  revealOrder keys: \"circle\", \"radii\", \"sector\", \"arc\", \"label\".\n"
            + "  Examples by topic:\n"
            + "    radius only      : { radius:90, showCenter:true, centerLabel:\"O\", radii:[{angle:0,label:\"r\"}] }\n"
            + "    diameter         : { radius:90, showCenter:true, centerLabel:\"O\", showDiameter:true, diameterLabel:\"d\" }\n"
            + "    sector 60 deg    : { radius:90, radii:[{angle:0,label:\"\"},{angle:60,label:\"\"}], sector:{startAngle:0,endAngle:60,fillColor:\"#fde68a\",showAngleArc:true,angleLabel:\"60 degrees\"} }\n"
            + "    arc length       : { radius:90, arc:{startAngle:0,endAngle:120,color:\"#ef4444\",label:\"arc\"} }\n"
            + "    plain circle     : { radius:90 }\n"
            + "  NEVER use polygonDiagram to represent a circle — polygonDiagram is for polygons only.\n\n"
            + "=== ANIMATION SCHEMA ===\n"
            + "animation: { enabled: true, revealOrder: [\"fieldName\",...], highlight: \"fieldName\"? }\n"
            + "revealOrder entries match data field names (e.g. \"axis\", \"ticks\", \"points\", \"filledCells\", \"rows\", \"cells\", \"bar\", \"shading\").\n\n"
            + "=== OVERLAY / PERSIST SCHEMA ===\n"
            + "To show a diagram building up across slides (e.g. draw triangle on slide 1, then add altitude on slide 2 without removing the triangle):\n"
            + "- Add \"persist\": true to the BASE slide. The renderer saves this diagram as the frozen background.\n"
            + "- Add \"overlay\": true to the NEXT slide. The renderer shows the persisted base frozen behind the new slide's sketch.\n"
            + "- On the overlay slide, set hideSides: true in the triangle data so the triangle sides are not redrawn on top of the frozen base.\n"
            + "- The overlay slide only renders its NEW elements (constructions, highlights, labels) with animation enabled.\n"
            + "- Example: slide N = triangle with persist:true. Slide N+1 = triangle with overlay:true, hideSides:true, constructions:[{type:\"altitude\",from:\"A\",label:\"h\"}].\n"
            + "- You can chain multiple overlay slides — each new overlay replaces the active overlay but keeps the same frozen base.\n\n"
            + "=== LESSON STRUCTURE RULES ===\n"
            + "1. Open with 1-2 avatar slides: a real-world hook or relatable problem. Never open with a formula or definition.\n"
            + "2. Use 1-2 mathSketch explanation slides to introduce what each diagram element means.\n"
            + "3. Worked example: sequence of mathSketch slides, one reasoning step per slide. Repeat the full diagram data field on every slide that reuses the same diagram.\n"
            + "4. After every 1-2 steps, add a checkpoint: mathSketch with bottomPanel.type \"question\". Ask what to do next, not just fact recall.\n"
            + "5. Introduce the formula only after at least one checkpoint. Use bottomPanel.type \"equation\" with KaTeX strings in the equations array.\n"
            + "6. Scatter 3-4 interactivequestion slides through the lesson to keep engagement.\n"
            + "7. Practice problem near the end: mathSketch, no highlight, shorter revealOrder, question panel with no hints. Student reasons independently.\n"
            + "8. Close with an avatar summary slide and a recommendation slide.\n"
            + "9. Generate at least 15 slides total.\n\n"
            + "=== FIELD RULES ===\n"
            + "- text field = natural spoken sentence the avatar says aloud. Speech-friendly: say 'x squared' not 'x^2', 'ninety degrees' not '90°'.\n"
            + "- SVG labels = short plain strings only: 6 cm, x, 90 degrees, A, B, C, ?, base, height.\n"
            + "- bottomPanel.type: explanation (intro), question (checkpoint), equation (formula), feedback (correction), freeText (open-ended typed answer with semantic check).\n"
            + "- For freeText panels: include correctAnswer field and optional topic field.\n"
            + "- layout: use \"persistentTop\" for worked examples and practice. Use \"fullDiagram\" for intro/concept slides with no interaction (caption-only).\n"
            + "- For interactivequestion: text = avatar spoken intro, question = screen question (no prefix), url = correct answer.\n"
            + "- Do NOT use images or videos for core math diagrams. Images only for real-world context.\n\n"
            + "=== OUTPUT FORMAT ===\n"
            + "Output a JSON array only. No markdown fences. No text outside the array.\n\n"
            + "=== EXAMPLE TRANSCRIPT (abridged — adapt to the actual topic) ===\n"
            + "[\n"
            + "{ \"text\": \"Let's get started!\", \"module\": \"start\" },\n"
            + "{ \"text\": \"Imagine you have some apples to share equally among friends.\", \"module\": \"avatar\", \"url\": \"title:Sharing Equally|Division splits a total into equal groups|Used every day when splitting food, time, or money\" },\n"
            + "{ \"text\": \"Let me check something first.\", \"module\": \"interactivequestion\", \"question\": \"If you have 12 apples and share them equally with 3 friends, how many does each friend get?\", \"url\": \"4\" },\n"
            + "{ \"text\": \"Let us count out eight objects and split them into two equal groups.\", \"module\": \"mathSketch\", \"sketchType\": \"countingObjects\", \"layout\": \"persistentTop\", \"data\": { \"objects\": 8, \"groups\": [{\"count\": 4, \"label\": \"Group 1\"}, {\"count\": 4, \"label\": \"Group 2\"}] }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"objects\", \"groups\"] }, \"bottomPanel\": { \"type\": \"explanation\", \"text\": \"We split 8 into 2 equal groups. Each group has 4.\" } },\n"
            + "{ \"text\": \"Look at this ten frame and tell me what is missing.\", \"module\": \"mathSketch\", \"sketchType\": \"tenFrame\", \"layout\": \"persistentTop\", \"data\": { \"totalCells\": 10, \"filledCells\": 7, \"highlightCells\": [8,9,10], \"label\": \"7 + ? = 10\" }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"frame\", \"filledCells\", \"highlightCells\"] }, \"bottomPanel\": { \"type\": \"question\", \"text\": \"How many more dots are needed to make 10?\", \"options\": [\"2\", \"3\", \"4\", \"7\"], \"correctAnswer\": \"3\" } },\n"
            + "{ \"text\": \"Let us show three fifths as a fraction bar.\", \"module\": \"mathSketch\", \"sketchType\": \"fractionBar\", \"layout\": \"persistentTop\", \"data\": { \"numerator\": 3, \"denominator\": 5, \"label\": \"3/5\" }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"bar\", \"shading\", \"label\"] }, \"bottomPanel\": { \"type\": \"explanation\", \"text\": \"Three out of five equal parts are shaded. This is three fifths.\" } },\n"
            + "{ \"text\": \"See how 4 times 6 looks as an array of rows and columns.\", \"module\": \"mathSketch\", \"sketchType\": \"arrayGrid\", \"layout\": \"persistentTop\", \"data\": { \"rows\": 4, \"columns\": 6, \"rowLabel\": \"4 rows\", \"columnLabel\": \"6 columns\", \"cellLabelMode\": \"none\" }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"rows\", \"columns\", \"cells\"] }, \"bottomPanel\": { \"type\": \"question\", \"text\": \"4 groups of 6 — what is the total?\", \"options\": [\"20\",\"24\",\"18\",\"28\"], \"correctAnswer\": \"24\" } },\n"
            + "{ \"text\": \"Let us balance both sides of the equation.\", \"module\": \"mathSketch\", \"sketchType\": \"balanceScale\", \"layout\": \"persistentTop\", \"data\": { \"left\": [{\"label\": \"x\", \"type\": \"variable\"}, {\"label\": \"3\", \"type\": \"number\"}], \"right\": [{\"label\": \"7\", \"type\": \"number\"}] }, \"animation\": { \"enabled\": true, \"highlight\": \"x\" }, \"bottomPanel\": { \"type\": \"question\", \"text\": \"To find x, what should we do to both sides?\", \"options\": [\"Add 3\",\"Subtract 3\",\"Multiply by 3\",\"Divide by 3\"], \"correctAnswer\": \"Subtract 3\" } },\n"
            + "{ \"text\": \"Let us plot these coordinate points on the grid.\", \"module\": \"mathSketch\", \"sketchType\": \"coordinatePlane\", \"layout\": \"persistentTop\", \"data\": { \"xRange\": [-5,5], \"yRange\": [-5,5], \"points\": [{\"x\":1,\"y\":2,\"label\":\"(1,2)\"},{\"x\":3,\"y\":4,\"label\":\"(3,4)\"}] }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"grid\",\"axes\",\"points\"] }, \"bottomPanel\": { \"type\": \"explanation\", \"text\": \"Each point is named by its x value first, then its y value.\" } },\n"
            + "{ \"text\": \"Now let us find the missing side of this right triangle.\", \"module\": \"mathSketch\", \"sketchType\": \"rightTriangle\", \"layout\": \"persistentTop\", \"data\": { \"points\": {\"A\":[100,240],\"B\":[100,80],\"C\":[380,240]}, \"labels\": {\"AB\":\"6 cm\",\"AC\":\"8 cm\",\"BC\":\"?\",\"angleA\":\"90 degrees\"}, \"showRightAngle\": true }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"AC\",\"AB\",\"BC\",\"angleA\"], \"highlight\": \"BC\" }, \"bottomPanel\": { \"type\": \"question\", \"text\": \"Which formula connects these three sides?\", \"options\": [\"a plus b equals c\",\"a squared plus b squared equals c squared\",\"a times b equals c\",\"c minus a equals b\"], \"correctAnswer\": \"a squared plus b squared equals c squared\" } },\n"
            + "{ \"text\": \"Here is the formula that connects the three sides.\", \"module\": \"mathSketch\", \"sketchType\": \"rightTriangle\", \"layout\": \"persistentTop\", \"data\": { \"points\": {\"A\":[100,240],\"B\":[100,80],\"C\":[380,240]}, \"labels\": {\"AB\":\"a\",\"AC\":\"b\",\"BC\":\"c\"}, \"showRightAngle\": true }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"AC\",\"AB\",\"BC\"] }, \"bottomPanel\": { \"type\": \"equation\", \"text\": \"The Pythagoras theorem states:\", \"equations\": [\"a^2 + b^2 = c^2\"], \"revealMode\": \"oneByOne\" } },\n"
            + "{ \"text\": \"Now let us try one on your own — no hints this time.\", \"module\": \"mathSketch\", \"sketchType\": \"rightTriangle\", \"layout\": \"persistentTop\", \"data\": { \"points\": {\"A\":[100,240],\"B\":[100,80],\"C\":[380,240]}, \"labels\": {\"AB\":\"5 cm\",\"AC\":\"12 cm\",\"BC\":\"?\",\"angleA\":\"90 degrees\"}, \"showRightAngle\": true }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"AC\",\"AB\",\"BC\"] }, \"bottomPanel\": { \"type\": \"freeText\", \"text\": \"What is the length of BC? Write your answer in centimetres.\", \"correctAnswer\": \"13 cm\", \"topic\": \"Pythagoras theorem\" } },\n"
            + "{ \"text\": \"Let us look at the shapes around us.\", \"module\": \"mathSketch\", \"sketchType\": \"shapeSet\", \"layout\": \"fullDiagram\", \"data\": { \"shapes\": [\"circle\",\"square\",\"triangle\",\"rectangle\",\"pentagon\",\"hexagon\"], \"labels\": [\"Circle\",\"Square\",\"Triangle\",\"Rectangle\",\"Pentagon\",\"Hexagon\"], \"highlightShape\": \"triangle\" }, \"animation\": { \"enabled\": true } },\n"
            + "{ \"text\": \"Let us look at the sides of a rectangle.\", \"module\": \"mathSketch\", \"sketchType\": \"polygonDiagram\", \"layout\": \"persistentTop\", \"data\": { \"shape\": \"rectangle\", \"width\": 200, \"height\": 100, \"labels\": [\"8 cm\",\"4 cm\",\"8 cm\",\"4 cm\"], \"showArea\": false }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"sides\",\"labels\"] }, \"bottomPanel\": { \"type\": \"question\", \"text\": \"What is the perimeter of this rectangle?\", \"options\": [\"12 cm\",\"24 cm\",\"32 cm\",\"16 cm\"], \"correctAnswer\": \"24 cm\" } },\n"
            + "{ \"text\": \"Here is an equilateral triangle — all three sides are equal.\", \"module\": \"mathSketch\", \"sketchType\": \"triangle\", \"layout\": \"persistentTop\", \"data\": { \"points\": {\"A\":[120,240],\"B\":[240,60],\"C\":[360,240]}, \"labels\": {\"AB\":\"6 cm\",\"BC\":\"6 cm\",\"CA\":\"6 cm\"}, \"angles\": {\"A\":\"60 degrees\",\"B\":\"60 degrees\",\"C\":\"60 degrees\"}, \"showArcAt\": [\"A\",\"B\",\"C\"], \"triangleType\": \"equilateral\" }, \"animation\": { \"enabled\": true, \"revealOrder\": [\"AB\",\"BC\",\"CA\",\"A\",\"B\",\"C\"] }, \"bottomPanel\": { \"type\": \"explanation\", \"text\": \"An equilateral triangle has three equal sides and three equal angles of 60 degrees each.\" } },\n"
            + "{ \"text\": \"Brilliant work today! Here is a summary of what we covered.\", \"module\": \"avatar\", \"url\": \"title:Summary|Key steps we used|Real-world uses of this concept\" },\n"
            + "{ \"text\": \"Would you like to explore more?\", \"module\": \"recommendation\", \"options\": \"topic1;topic2;topic3;topic4\" },\n"
            + "{ \"text\": \"Thank you for learning with me today.\", \"module\": \"end\" }\n"
            + "]";

        opts.Messages.Add(new ChatMessage(ChatRole.User, userMessage));
        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", opts);
        return response.Value.Choices.First().Message.Content;
    }

    private async Task<string> GetGeneralTranscriptAsync(string query, string priorContext)
    {
        var opts = new ChatCompletionsOptions { Temperature = 0.001f, MaxTokens = 4000 };

        string systemPrompt = "You are a teacher who uses a creative lesson combining images, videos and text to teach about any topic.";
        if (!string.IsNullOrEmpty(priorContext))
        {
            systemPrompt += "\n\n[Prior learning context for this student — use this to personalise the lesson] These are the topics, subtopics, questions already covered by you for the same student. \n"
                + priorContext
                + "\nIf the student has clearly covered related content before, open the lesson by briefly acknowledging what they already know (don't say last lesson because this context can be from any previous bunch of lessons any time ago), build the new lesson's content on top of what the student already has covered since you are the teacher, and connect it to this new topic. Otherwise start normally. Do not force a connection if the prior context is unrelated. If the previous topics are connected to the current one, then not just at the start, but you can make more references to older lessons at any point in the lesson.";
        }

        opts.Messages.Add(new ChatMessage(ChatRole.System, systemPrompt));
        opts.Messages.Add(new ChatMessage(ChatRole.User,
        $@"
        give me a lesson transcript for the topic {query} including google images, generated images, YouTube videos, quiz questions, interactive questions, and recommendations strictly similar to the below json template. If you want to show images or a video, please only give super specific prompt for image search or video search in Google search api, I will use the prompt separately to call search api. If a list has to be shown in image, split each item of list into a separate transcript item. Finish with a summary text also. Focus on storytelling, make it engaging and fun. If applicable, use examples. If applicable, talk about applications. If math or formula is involved, the text part should sound correct when converted to speech. Eg. should be x squared instead of x2. should be two x instead of 2x. At the end, before Thank you slide, provide 4 options to deepdive on a particular part of lesson or pivot to a related topic. For genimage, make sure to have atleast 4-5 lines of text field to speak (natural like a teacher would use it to explain the concept). The text must NEVER reference the image directly — never say 'in this generated image', 'in this image', 'as you can see in this illustration', 'here is a generated image', 'this image shows', or any similar phrase. Instead, speak as if you are naturally explaining the concept to a student, as though the image is just there in the background. Start mid-thought, e.g. 'One of the most fascinating things about X is...' or 'Think about how Y works in real life...'. Provide a detailed image generation prompt in the url field. Keep the generated image kids friendly like it's from a science book. The generated image should not have any text on it strictly.
        DEPTH REQUIREMENTS: Generate at least 20 slides total (not counting quiz or interactive question slides). Every concept must include: why it matters in the real world, a concrete example with numbers or names, and any common misconception students have. Where relevant, include historical context or who discovered it.
        For avatar modules, the text field must be at least 5-6 full sentences of substantive explanation — think of it as a teacher narrating the slide content out loud with genuine depth, not just labeling it. The text must connect the bullet points or formula on screen into a flowing, insightful explanation. Never write filler phrases like 'as you can see' or 'this is important'. For image modules, the text field must also be at least 4-5 sentences describing what the image shows, what to notice in it, and why it matters to the topic.
        For avatar modules, url must have at least 4 items separated by |; optionally start with title: for a bold heading (e.g. title:Pythagoras Theorem); plain items are rendered as bullets; prefix any LaTeX expression with formula: to render it as a math formula (e.g. formula:a^2 + b^2 = c^2); you can freely mix bullets and formula: items in one slide (e.g. title:Quadratic Formula|Two solutions exist|formula:x = \frac{{-b \pm \sqrt{{b^2-4ac}}}}{{2a}}).
        ANIMATIONS: Only include manim animations (module: ""manim"") if the topic is a STEM subject (mathematics, physics, chemistry, biology, computer science, engineering). For all other topics such as history, geography, language, arts, or social studies, replace any animation slots with genimage or video slides instead. If STEM, 2 manim animations are enough and keep them as close to the end as possible since they take a while to generate. Provide a super detailed manim prompt in the url field.
        interactive questions should be atleast 4-5 in number. They are meant to make the lesson more interactive. They should be checking what the student already knows. Make sure the interactive questions are dispersed evenly across the lesson and not concentrated in one part of the lesson. For interactivequestion modules: the text field is what the avatar speaks aloud (a natural sentence leading into the question, e.g. 'Let me check what you already know about this.'); the question field is the actual question shown on screen — it must be a plain question with NO prefix like 'Interactive question -' or 'Quick check:' or any label whatsoever, just the question itself. url field should contain the answer.
        Keep the lesson language natural and kid friendly and should seem like you are talking to the student.
        STORYTELLING: The lesson must flow as one connected narrative, not a collection of random facts. Start with a hook — a surprising fact, a relatable question, or a real-world mystery that the topic will answer. Every slide must feel like the next chapter in that story. Use transitions between slides so each one naturally follows from the previous (e.g. 'Now that we know X, here's where it gets interesting...', 'But wait — this raises a question...'). Build curiosity before revealing answers. The summary at the end should close the story arc by tying back to the opening hook.

        output template:
        [
        {{ ""text"": ""Let's get started!"", ""module"": ""start"" }},
        {{ ""text"": ""Today, we are learning about the Pythagoras theorem."", ""module"": ""avatar"", ""url"": ""title:Pythagoras Theorem|Relates the three sides of a right triangle|One of the most famous theorems in mathematics"" }},
        {{ ""text"": ""First, let's see what you have already learnt earlier"", ""module"": ""avatar"", ""url"": ""title:Revision of what you already know|Relates the three sides of a right triangle|One of the most famous theorems in mathematics"" }},
        {{ ""text"": ""Pythagoras theorem states the square of sides summed is square of hypotenuse"", ""module"": ""avatar"", ""url"": ""title:The Theorem|The relationship between the sides|formula:a^2 + b^2 = c^2"" }},
        {{ ""text"": ""Time for a quick test on Pythagoras theorem."", ""module"": ""quiz"", ""question"":""What is the sum of square of the other two sides?"",""answer"":""hypotenuse"",""options"":""sideA; sideB; hypotenuse; center"" }},
        {{ ""text"": ""Here is a visual proof of the Pythagoras theorem."", ""module"": ""image"", ""url"": ""Pythagoras Theorem Proof images"" }},
        {{ ""text"": ""Let me check what you already know about this."", ""module"": ""interactivequestion"", ""question"": ""What is the longer side of a right triangle called?"", ""url"": ""hypotenuse"" }},
        {{ ""text"": ""One of the most remarkable things about the Pythagoras theorem is how it connects three simple numbers into a perfect relationship."", ""module"": ""genimage"", ""url"": ""Pythagoras Theorem right triangle with squares on each side, educational diagram, kids science book style"" }},
        {{ ""text"": ""Here is a visual proof of the Pythagoras theorem."", ""module"": ""manim"", ""url"": ""Proof video is to be created. One labeled triangle and 3 squares each aligned on one side of triangle"" }},
        {{ ""text"": ""Here is another one for you."", ""module"": ""interactivequestion"", ""question"": ""What are the two shorter sides of a right triangle called?"", ""url"": ""shorter sides"" }},
        {{ ""text"": ""Watch this video to see a practical application."", ""module"": ""video"", ""url"": ""Practical example of pythagoras theorem video"" }},
        {{ ""text"": ""Here is a visual usage of the Pythagoras theorem formula."", ""module"": ""manim"", ""url"": ""A video explaining the formula with example numbers"" }},
        {{ ""text"": ""To summarise, pythagoras theorem is crucial in its real world applications"", ""module"": ""avatar"", ""url"": ""title:Summary|Used in architecture, navigation and physics|Foundation of trigonometry"" }},
        {{ ""text"": ""Time for a quick test on Pythagoras theorem."", ""module"": ""quiz"", ""question"":""What is the sum of square of the other two sides?"",""answer"":""hypotenuse"",""options"":""sideA; sideB; hypotenuse; center"" }},
        {{ ""text"": ""Would you to like to learn more?"", ""module"": ""recommendation"", ""options"": ""Pythagoras; Area of right triangles; isoceles right triangle; practical applications of pythagoras theorem"" }},
        {{ ""text"": ""Thank you for watching."", ""module"": ""end"" }}
        ]
        "));

        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", opts);
        return response.Value.Choices.First().Message.Content;
    }

    [HttpGet("CheckAnswer")]
    public async Task<bool> CheckAnswer([FromQuery] string userAnswer, [FromQuery] string correctAnswer)
    {
        isUserAnAllowedTester();

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 10
        };

        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are an answer evaluator. Respond with only 'true' or 'false'."));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
            $"Does the student's answer semantically match the correct answer?\nStudent answer: {userAnswer}\nCorrect answer: {correctAnswer}\nReply with only 'true' if the meaning is the same or equivalent, or 'false' if it is not."));

        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);
        var reply = response.Value.Choices.First().Message.Content.Trim().ToLower();
        return reply.Contains("true");
    }

    //https://46qcctwitk.execute-api.us-east-2.amazonaws.com/test
    [HttpGet("CheckAnswerWithExplanation")]
    public async Task<IActionResult> CheckAnswerWithExplanation([FromQuery] string userAnswer, [FromQuery] string correctAnswer, [FromQuery] string question, [FromQuery] string topic)
    {
        isUserAnAllowedTester();

        // Step 1: Semantic match check
        var matchOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 10
        };
        matchOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are an answer evaluator. Respond with only 'true' or 'false'."));
        matchOptions.Messages.Add(new ChatMessage(ChatRole.User,
            $"Does the student's answer semantically match the correct answer?\nStudent answer: {userAnswer}\nCorrect answer: {correctAnswer}\nReply with only 'true' if the meaning is the same or equivalent, or 'false' if it is not."));
        var matchResponse = await _openAiClient.GetChatCompletionsAsync("gpt-5", matchOptions);
        bool isCorrect = matchResponse.Value.Choices.First().Message.Content.Trim().ToLower().Contains("true");

        // Step 2: Generate explanation text for the avatar to speak
        var explanationOptions = new ChatCompletionsOptions
        {
            Temperature = 0.7f,
            MaxTokens = 80
        };
        explanationOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a friendly, enthusiastic school teacher speaking directly to a student. Keep responses short and warm — 1 to 2 sentences only."));
        explanationOptions.Messages.Add(new ChatMessage(ChatRole.User,
            $"We are in a lesson about \"{topic}\". The question asked was: \"{question}\". The correct answer is: \"{correctAnswer}\". The student answered: \"{userAnswer}\". They were {(isCorrect ? "correct" : "incorrect")}. Give a brief spoken explanation of why this is the answer, connecting it to the lesson topic, in a way a teacher would say it out loud to a student. Do not start with 'The correct answer is' — assume the answer is already shown on screen."));
        var explanationResponse = await _openAiClient.GetChatCompletionsAsync("gpt-5", explanationOptions);
        string explanation = explanationResponse.Value.Choices.First().Message.Content.Trim();

        // Step 3: Generate image prompt and fetch image
        string imageUrl = "";
        try
        {
            string imagePrompt = await CallOpenAPIForAnswerImagePrompt(correctAnswer, question, topic);
            string falApiKey = _secretsConfig.FalAiKey;
            string falEndpoint = "https://fal.run/fal-ai/flux-1/schnell";

            using var httpClient = new HttpClient();
            httpClient.DefaultRequestHeaders.Add("Authorization", $"Key {falApiKey}");
            var requestBody = new { prompt = imagePrompt, image_size = "landscape_4_3", num_images = 1 };
            var json = JsonSerializer.Serialize(requestBody);
            var content = new StringContent(json, Encoding.UTF8, "application/json");
            var falResponse = await httpClient.PostAsync(falEndpoint, content);
            var responseBody = await falResponse.Content.ReadAsStringAsync();
            if (falResponse.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(responseBody);
                imageUrl = doc.RootElement.GetProperty("images")[0].GetProperty("url").GetString() ?? "";
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"CheckAnswerWithExplanation image generation error: {ex.Message}");
        }

        return Ok(new { isCorrect, imageUrl, explanation });
    }

    private async Task<string> CallOpenAPIForAnswerImagePrompt(string answer, string question, string topic)
    {
        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.7f,
            MaxTokens = 300
        };
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a creative prompt writer for an educational image generator used in a school app for children."));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
            $@"We are in a lesson about ""{topic}"". A student was asked the question: ""{question}"". The correct answer is: ""{answer}"".
Write a vivid image generation prompt for a colorful, fun, school-style illustration that visually represents this answer in the context of the lesson topic.
The image should look like a bright educational poster or a page from a children's textbook — bold colors, clear shapes, friendly and engaging.
Style: flat illustration, vibrant palette, primary colors, simple shapes, cheerful school aesthetic.
No text, letters, symbols, or numbers should appear anywhere in the image.
Surfaces, signs, boards, and books must remain blank.
Do not reference real people or political figures. Focus on the concept visually.
Return only the image prompt, no extra explanation."));

        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);
        return response.Value.Choices.First().Message.Content.Trim();
    }

    [HttpPost("GetDoubtAnswerTranscript")]
    public async Task<string> CallOpenApiForDoubt([FromQuery] string query, [FromBody] DoubtTranscriptRequest body)
    {
        isUserAnAllowedTester();

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 2000
        };

        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System,
            "You are a teacher who uses a creative lesson combining images, videos and text to teach about any topic. You have been teaching the student already and following is the lesson content you have covered so far: "
            + body.TranscriptCovered + " and lesson content left is " + body.TranscriptLeft));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
        $@"
        The student has a doubt. Their query is: {query}. Give me a clear, thorough text-only answer to this doubt. The answer should be 4-6 avatar slides that together form a complete explanation. Each slide's text must be 3-4 full sentences. Speak naturally like a teacher explaining to a student. Do not reference images or videos. Do not say things like 'great question'.
        Each slide must have a url field with a title and 3-4 bullet points in this exact format: title:Slide Title|bullet point one|bullet point two|bullet point three. You may also use formula: prefix for any math expressions (e.g. formula:a^2 + b^2 = c^2). The url field is what gets displayed on the canvas so make the bullets genuinely informative, not just labels.
        Return only a JSON array of avatar slides in the format below. No other keys, no wrapping object.
        [
        {{ ""text"": ""Okay, let me clarify that for you. ..."", ""module"": ""avatar"", ""url"": ""title:Slide Title|Key point one|Key point two|Key point three"" }},
        {{ ""text"": ""Here is the key idea behind this. ..."", ""module"": ""avatar"", ""url"": ""title:Core Concept|Explanation bullet one|Explanation bullet two|formula:relevant formula if any"" }},
        {{ ""text"": ""A good way to think about it is this. ..."", ""module"": ""avatar"", ""url"": ""title:Another Angle|Bullet one|Bullet two|Bullet three"" }},
        {{ ""text"": ""To summarise the answer to your question: ..."", ""module"": ""avatar"", ""url"": ""title:Summary|Takeaway one|Takeaway two|Takeaway three"" }}
        ]
        "));

        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);
        var reply = response.Value.Choices.First().Message.Content;
        return reply;
    }

    //modern looking dark coloured simple background image for a virtual classroom to give it a vibe like that of a planetoreum on the topic - Pythagoras theorem
    [HttpGet("RefineTranscript")]
    public async Task<string> CallOpenApiToRefineTranscript([FromQuery] string query, [FromQuery] string transcript)
    {
        isUserAnAllowedTester();

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 1000
        };
        var topic = query;

        var refinePrompt = $@"
        Refine the following lesson transcript to tell a better, more engaging story for the topic {topic}.
        Do not add or remove items. Do not reorder items. Do not add or remove keys.
        Only change ""text"" values to improve content (Don't touch ""question"", ""answer"", ""options"", ""url"" strings). Keep JSON valid and return only the JSON array.

        Audience & style

        Audience: audience; e.g., Grade 8 / adult beginners

        Tone: tone; e.g., friendly, energetic, concise

        Goals: storytelling, smooth transitions, tangible examples, real-world applications

        Voice for TTS: math should be speech-friendly (say “x squared”, “two x”, etc.)

        Hard constraints

        Keep the array length identical.

        Keep the original order of objects.


        Only edit ""text"" values to improve clarity/storytelling.

        Keep language storylike and engaging.

        Original JSON
        {transcript}
        model output:
        [
        {{ ""text"": ""Click Continue"", ""module"": ""start"" }},
        {{ ""text"": ""Today, we are learning about the Pythagoras theorem."", ""module"": ""avatar"" }},
        {{ ""text"": ""How was the Pythagoras theorem lesson."", ""module"": ""avatar"" }},
        {{ ""text"": ""Time for a quick test on Pythagoras theorem."", ""module"": ""quiz"", ""question"":""What is the sum of square of the other two sides?"",""answer"":""hypotenuse"",""options"":""sideA; sideB; hypotenuse; center"" }},
        {{ ""text"": ""Here is a visual proof of the Pythagoras theorem."", ""module"": ""image"", ""url"": ""Pythagoras Theorem Proof images"" }},
        {{ ""text"": ""Here is a visual proof of the Pythagoras theorem."", ""module"": ""manim"", ""url"": ""Proof video is to be created. One labeled triangle and 3 squares each aligned on one side of triangle"" }},
        {{ ""text"": ""Watch this video to see a practical application."", ""module"": ""video"", ""url"": ""Practical example of pythagoras theorem video"" }},
        {{ ""text"": ""Here is a visual usage of the Pythagoras theorem formula."", ""module"": ""manim"", ""url"": ""A video explaining the formula with example numbers"" }},
        {{ ""text"": ""To summarise, pythagoras theorem is crucial in its real world applications"", ""module"": ""avatar"" }},
        {{ ""text"": ""Time for a quick test on Pythagoras theorem."", ""module"": ""quiz"", ""question"":""What is the sum of square of the other two sides?"",""answer"":""hypotenuse"",""options"":""sideA; sideB; hypotenuse; center"" }},
        {{ ""text"": ""Would you to like to learn more?"", ""module"": ""recommendation"", ""options"": ""Pythagoras; Area of right triangles; isoceles right triangle; practical applications of pythagoras theorem"" }},
        {{ ""text"": ""Thank you for watching."", ""module"": ""end"" }}
        ]
        ";
        // Add messages to the ChatCompletionsOptions
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a teacher's editor who refines a creative lesson combining images, videos and text to teach about any topic."));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
        refinePrompt
        ));

        // Get chat completions
        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);
        Console.WriteLine(response.ToString());

        // Return the response
        var reply = response.Value.Choices.First().Message.Content;
        Console.WriteLine(reply);
        return reply;
    }

    [HttpGet("GetOptionsBackground")]
    public async Task<string> GetOptionsBackground([FromQuery] string options)
    {
        isUserAnAllowedTester();
        var searchId = "24800e614696a4595";
        string apiKey = _secretsConfig.GoogleSearchKey;

        string baseUrl = "https://www.googleapis.com/customsearch/v1";


        using HttpClient client = new();
        string[] parts = options.Split(";");
        List<string> recommendationUrls = new();

        foreach (string part in parts)
        {
            string requestUrl = $"{baseUrl}?key={apiKey}&cx={searchId}&q={part}&searchType=image";
            Console.WriteLine(part);
            var response = await client.GetFromJsonAsync<GoogleSearchResponse>(requestUrl);

            var count = 0;
            List<string> urls = new();

            if (response?.Items != null)
            {
                foreach (var item in response.Items)
                {
                    urls.Add(item.Link);
                    count++;

                    if (count == 10) // Collect up to 10 raw URLs before filtering
                    {
                        break;
                    }
                }

                // **Filter only valid images**
                var validUrl = await GetFirstValidImageUrl(urls);
                recommendationUrls.Add(validUrl);
            }
        }
        return string.Join(";", recommendationUrls);
    }
    async Task<string> GetFirstValidImageUrl(List<string> urls)
    {
        using HttpClient client = new();

        foreach (var url in urls)
        {
            try
            {
                using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));

                if (response.IsSuccessStatusCode && response.StatusCode == HttpStatusCode.OK)
                {
                    Console.WriteLine("image call succeeded");
                    return url;
                }
                Console.WriteLine("image call failed");
            }
            catch
            {
                Console.WriteLine("image can't be loaded");
                // Skip images that cannot be loaded
            }
        }

        return "";
    }

    [HttpPost("GetImage")]
    public async Task<ImageDescriptionResponse> CallGoogleImageSearch([FromQuery] string imageQuery, [FromQuery] string topic, [FromQuery] string currentCaption, [FromBody] GetImageRequest body)
    {
        isUserAnAllowedTester();
        var searchId = "24800e614696a4595";
        string apiKey = _secretsConfig.GoogleSearchKey;

        string baseUrl = "https://www.googleapis.com/customsearch/v1";
        string requestUrl = $"{baseUrl}?key={apiKey}&cx={searchId}&q={imageQuery}&searchType=image";

        using HttpClient client = new();
        var response = await client.GetFromJsonAsync<GoogleSearchResponse>(requestUrl);
        Console.WriteLine("urls list => " + body.UrlsCovered);
        List<string> urlsList = Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(body.UrlsCovered ?? "[]");
        Console.WriteLine(urlsList);

        var count = 0;
        List<string> urls = new();

        if (response?.Items != null)
        {
            foreach (var item in response.Items)
            {
                if (urlsList != null && urlsList.Contains(item.Link))
                {
                    continue;
                }
                urls.Add(item.Link);
                count++;

                if (count == 10) // Collect up to 10 raw URLs before filtering
                {
                    break;
                }
            }

            // **Filter only valid images**
            var validUrls = await GetValidImageUrls(urls);
            Console.WriteLine("valid urls => " + string.Join(",", validUrls));

            //var validUrls = urls;
            
            //return new ImageDescriptionResponse { Url = validUrls.FirstOrDefault() ?? "error", NewCaption = currentCaption };
            var imageUrlAndCaption = await GenerateImageDescription(imageQuery, topic, validUrls, body.TranscriptCovered);
            Console.WriteLine(validUrls.ToString());
            Console.WriteLine(imageUrlAndCaption.ToString());

            if (imageUrlAndCaption.Url == "error")
            {
                return new ImageDescriptionResponse { Url = validUrls.FirstOrDefault() ?? "error", NewCaption = currentCaption };
            }

            return imageUrlAndCaption;
        }

        return new ImageDescriptionResponse { Url = "error", NewCaption = "error" };
    }

    async Task<List<string>> GetValidImageUrls(List<string> urls)
    {
        List<string> validUrls = new();
        using HttpClient client = new();

        foreach (var url in urls)
        {
            try
            {
                using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));

                if (response.IsSuccessStatusCode && response.StatusCode == HttpStatusCode.OK)
                {
                    Console.WriteLine("image call succeeded");
                    validUrls.Add(url);
                }
                Console.WriteLine("image call failed");
            }
            catch
            {
                Console.WriteLine("image can't be loaded");
                // Skip images that cannot be loaded
            }

            if (validUrls.Count == 10) // Limit to 10 valid images
                break;
        }

        return validUrls;
    }

    [HttpGet("GetVideo")]
    public async Task<string> CallGoogleImageSearchForVideo([FromQuery] string videoQuery)
    {
        isUserAnAllowedTester();
        var searchId = "24800e614696a4595";

        string apiKey = _secretsConfig.GoogleSearchKey;
        videoQuery = videoQuery + " youtube short";

        string baseUrl = "https://www.googleapis.com/customsearch/v1";
        string requestUrl = $"{baseUrl}?key={apiKey}&cx={searchId}&q={videoQuery}";

        using HttpClient client = new();
        var response = await client.GetFromJsonAsync<GoogleSearchResponse>(requestUrl);

        if (response?.Items != null)
        {
            return response.Items[0].Link;
        }

        return "";
    }

    [HttpPost("GetShortVideos")]
    public async Task<ShortVideoResponse> CallYoutubeSearchForVideo([FromQuery] string videoQuery, [FromQuery] string lessonText, [FromQuery] string currentCaption, [FromBody] GetShortVideosRequest body)
    {
        isUserAnAllowedTester();
        string apiKey = _secretsConfig.GoogleVideoSearchKey;
        using HttpClient client = new();
        string searchQuery = videoQuery;
        string searchUrl = $"https://www.googleapis.com/youtube/v3/search" +
                           $"?part=snippet&type=video&q={Uri.EscapeDataString(searchQuery)}" +
                           $"&videoDuration=short&maxResults=10&key={apiKey}";
        List<string> urlsList = Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(body.UrlsCovered ?? "[]");
        Console.WriteLine(urlsList);

        try
        {
            // Step 1: Search for videos
            HttpResponseMessage searchResponse = await client.GetAsync(searchUrl);
            searchResponse.EnsureSuccessStatusCode();
            string searchJson = await searchResponse.Content.ReadAsStringAsync();

            var searchData = JsonSerializer.Deserialize<YouTubeSearchResponse>(searchJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (searchData?.Items == null || searchData.Items.Count() == 0)
            {
                Console.WriteLine("No videos found.");
                return new ShortVideoResponse { NewCaption = "none", VideoId = "none" };
            }

            // Collect Video IDs for the second API call
            var videoIds = string.Join(",", searchData.Items.Where(v => urlsList == null || !urlsList.Contains(v.Id.VideoId)).Select(v => v.Id.VideoId));


            // Step 2: Get video details (to check embeddability)
            string videoDetailsUrl = $"https://www.googleapis.com/youtube/v3/videos" +
                                     $"?part=status,snippet&id={videoIds}&key={apiKey}";

            HttpResponseMessage videoResponse = await client.GetAsync(videoDetailsUrl);
            videoResponse.EnsureSuccessStatusCode();
            string videoJson = await videoResponse.Content.ReadAsStringAsync();

            var videoData = JsonSerializer.Deserialize<YouTubeVideoResponse>(videoJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (videoData?.Items == null || videoData.Items.Count() == 0)
            {
                Console.WriteLine("No valid videos found.");
                return new ShortVideoResponse { NewCaption = "none", VideoId = "none" };
            }

            // Find first playable video
            foreach (var item in videoData.Items)
            {
                Console.WriteLine(item.Status.Embeddable);
                Console.WriteLine(item.Status.PrivacyStatus);
                if (item.Status.Embeddable && item.Status.PrivacyStatus == "public")
                {
                    string videoTitle = item.Snippet.Title;
                    string videoUrl = $"https://www.youtube.com/watch?v={item.Id}";
                    string videoDescription = item.Snippet.Description;
                    string videoId = item.Id;

                    try
                    {
                        string newContext = await GetTranscriptFromVideo(videoId, lessonText, videoTitle, videoDescription, currentCaption);
                        Console.WriteLine($"Title: {videoTitle}");
                        Console.WriteLine($"URL: {videoUrl}");
                        return new ShortVideoResponse { VideoId = videoId, NewCaption = newContext };
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error fetching transcript: {ex.Message}");
                        return new ShortVideoResponse { VideoId = videoId, NewCaption = currentCaption };
                    }
                }
            }

            Console.WriteLine("No embeddable videos found.");
            return new ShortVideoResponse { NewCaption = "none", VideoId = "none" };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex.Message}");
            return new ShortVideoResponse { VideoId = "", NewCaption = "error" };
        }
    }




    [HttpGet("GenerateImage")]
    public async Task<string> GenerateImage([FromQuery] string prompt)
    {
        isUserAnAllowedTester();
        while (true)
        {
            string dallePrompt = await CallOpenAPIForDallEPrompt(prompt);
            Console.WriteLine(dallePrompt);
            string endpoint = "https://plato-openai-eus.openai.azure.com";
            //string apiKey = _secretsConfig.DallEKey;
            string apiKey = _secretsConfig.DallEKey;
            string MODEL_ID="gemini-3.1-flash-image-preview";
            string GENERATE_CONTENT_API="streamGenerateContent";
            // Initialize the client
            //var client = new OpenAIClient(new Uri("https://plato-openai-eus.openai.azure.com/openai/deployments/dall-e-3/images/generations?api-version=2024-04-01-preview"), new AzureKeyCredential(apiKey));
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{MODEL_ID}:{GENERATE_CONTENT_API}?key={apiKey}";
            try
            {
                // Prepare the image generation request
                // var imageGenerationRequest = new ImageGenerationOptions()
                // {
                //     //Prompt = $"A visually engaging background illustrating {prompt}. The scene is designed for a classroom or educational setting, with clear, dark visuals that serve as a background as the teacher explains the topic. The style is professional yet inviting, with a balance of clarity and creativity. The image should be dimly-lit and dark, with a clean composition that enhances learning on a different board in front without distractions. The image should contain no text, symbols, or letters of any kind. The image should be purely visual, with no text, symbols, or letters appearing anywhere. No writing on boards, walls, books, or on any objects.", // The prompt for image generation
                //     Prompt = dallePrompt,
                //     Size = "1024x1024" // The image size (options: 256x256, 512x512, 1024x1024)
                // };

                // // Call the image generation model (replace "dall-e" with the correct model ID)
                // var response = await client.GetImageGenerationsAsync(imageGenerationRequest);

                // // Handle response (e.g., access image URL)
                // var image = response.Value.Data[0];
                // Console.WriteLine($"Generated image URL: {image}");


                // // Return the image URL as a response
                // return image.Url.ToString();
                var imageGenerationRequest = new
                {
                    contents = new[]
                    {
                        new
                        {
                            role = "user",
                            parts = new[]
                            {
                                new
                                {
                                    text = dallePrompt
                                }
                            }
                        }
                    },
                    generationConfig = new
                    {
                        responseModalities = new[] { "IMAGE" },
                        thinkingConfig = new
                        {
                            thinkingLevel = "MINIMAL"
                        },
                        imageConfig = new
                        {
                            imageSize = "1K"
                        }
                    }
                };
                using (var httpClient = new HttpClient())
                {
                    httpClient.DefaultRequestHeaders.Add("api-key", apiKey);
                    var json = JsonSerializer.Serialize(imageGenerationRequest);
                    var content = new StringContent(json, Encoding.UTF8, "application/json");

                    var response = await httpClient.PostAsync(url, content);
                    var responseBody = await response.Content.ReadAsStringAsync();
                    //Console.WriteLine(responseBody);
                    // var imageResponse = JsonSerializer.Deserialize<ImageList>(responseBody);
                    // string imageUrl = "";
                    // if (imageResponse != null && imageResponse.data != null)
                    //     imageUrl = imageResponse?.data[0]?.url ?? "";
                    // else
                    //     throw new Exception("filtered");

                    var responses = JsonSerializer.Deserialize<List<ImageResponse>>(responseBody);

                    string imageData = "";
                    var firstResponse = responses?.FirstOrDefault();
                    var firstCandidate = firstResponse?.candidates?.FirstOrDefault();
                    var firstPart = firstCandidate?.content?.parts?.FirstOrDefault();

                    var base64 = firstPart?.inlineData?.data;
                    var mimeType = firstPart?.inlineData?.mimeType ?? "image/jpeg";

                    if (!string.IsNullOrWhiteSpace(base64))
                    {
                        imageData = $"data:{mimeType};base64,{base64}";
                    }
                    else
                    {
                        throw new Exception("filtered or invalid response");
                    }

                    return imageData;
                }

            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.Message);
                continue;
            }
        }

    }


    [HttpGet("GenerateSlideImage")]
    public async Task<IActionResult> GenerateSlideImage([FromQuery] string prompt)
    {
        isUserAnAllowedTester();
        string falApiKey = _secretsConfig.FalAiKey;
        string falEndpoint = "https://fal.run/fal-ai/nano-banana-2";

        while (true)
        {
            try
            {
                using var httpClient = new HttpClient();
                httpClient.DefaultRequestHeaders.Add("Authorization", $"Key {falApiKey}");

                var requestBody = new
                {
                    prompt = prompt,
                    image_size = "landscape_4_3",
                    num_images = 1
                };

                var json = JsonSerializer.Serialize(requestBody);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var response = await httpClient.PostAsync(falEndpoint, content);
                var responseBody = await response.Content.ReadAsStringAsync();
                Console.WriteLine($"fal.ai response: {responseBody}");

                if (!response.IsSuccessStatusCode)
                {
                    Console.WriteLine($"fal.ai error ({response.StatusCode}): {responseBody}");
                    continue;
                }

                using var doc = JsonDocument.Parse(responseBody);
                var imageUrl = doc.RootElement
                    .GetProperty("images")[0]
                    .GetProperty("url")
                    .GetString() ?? "";

                if (string.IsNullOrWhiteSpace(imageUrl))
                {
                    Console.WriteLine("fal.ai returned empty image URL, retrying...");
                    continue;
                }

                return Ok(new { url = imageUrl });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GenerateSlideImage error: {ex.Message}");
                continue;
            }
        }
    }


    [HttpGet("GenerateImageDescription")]
    public async Task<ImageDescriptionResponse> GenerateImageDescription([FromQuery] string prompt, [FromQuery] string topic, [FromQuery] List<string> imgUrls, string transcriptCovered)
    {
        isUserAnAllowedTester();
        Console.WriteLine(imgUrls);
        prompt = $"given than we found this image by looking for {prompt}, what more details can you add to this information that can be taught to students as part of a lesson on {topic}. To avoid repetition, keep in mind that the lesson content covered so far is {transcriptCovered}. Modify the input caption appropriately and return only the new caption without any title or exta words. Explain in less than 50 words. Also don't say AI like things like this image illustrates, highlights etc. It should be natural. This is part of a lesson a teacher teaches and this is a video slide. So keep it second person and explain it well";
        ImageDescriptionResponse modifiedCaptionUrlList = await GenerateImageDescriptionOpenAIHelper(prompt, imgUrls);
        return modifiedCaptionUrlList;
    }

    [HttpGet("GetShortVideosBasedTranscript")]
    public async Task<string> GetTranscriptFromVideo([FromQuery] string videoId, [FromQuery] string lessonText, [FromQuery] string title, [FromQuery] string description, [FromQuery] string currentCaption)
    {
        //isUserAnAllowedTester();   
        var transcript = GetYouTubeTranscript("https://www.youtube.com/watch?v=" + videoId);

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 4000
        };

        // Add messages to the ChatCompletionsOptions
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a caption enhancing assistant for videos. Don't say anything lie Stay tuned for more insights into the applications of this law in our next video because you should not worry or talk about the youtube channel, next video and so on. Your job is to only give an enhanced caption to a user learning about a topic through this video as part of a different lesson plan. Also, start with 'In this video'"));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
        $@"
            The user has to be shown a youtube video. The current video caption is {lessonText}. The title of the video is {title}. The description of the video is {description}. The available trascript is {transcript}. Please use this and create a new caption can be upto 3-4 lines. Don't say things like this video illustrates or highlights etc which are robotic and AI like. It should be natural. This is part of a lesson a teacher teaches and this is a video slide. So keep it second person and explain it well."));

        // Get chat completions

        Console.WriteLine("Making GPT Call");
        // Get chat completions
        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);
        // Return the response
        var reply = response.Value.Choices.First().Message.Content;
        return reply;
    }

    [HttpGet("GenerateVideo")]
    public async Task<ManimVideoResponse> GenerateVideo([FromQuery] string videoQuery, [FromQuery] string caption)
    {
        //isUserAnAllowedTester();   
        string videoUrl = "error";
        string manimExplanation = "";
        string videoPath = "";
        string exceptionMessage = "";
        string manimScript = "";
        int count = 0;
        while (true)
        {
            try
            {
                ManimOpenAIResponse manimResponse = await GenerateManimScript(videoQuery, caption, exceptionMessage, manimScript);
                manimScript = manimResponse.script;
                string guidString = Guid.NewGuid().ToString();
                manimExplanation = manimResponse.text;
                Console.WriteLine("Begin Manim Generation");
                string scriptPath = Path.Combine(Path.GetTempPath(), "generated_manim" + guidString + ".py");
                await System.IO.File.WriteAllTextAsync(scriptPath, manimScript);
                Console.WriteLine("Begin Video Generation");
                videoPath = await RunManim(scriptPath, guidString);
            }
            catch (Exception ex)
            {
                exceptionMessage = ex.Message;
                Console.WriteLine(exceptionMessage);
                Console.WriteLine("Error in Video Generation");
                count++;
                if (count == 3)
                {
                    return new ManimVideoResponse()
                    {
                        Url = "error",
                        NewCaption = "error"
                    };
                }
                continue;
            }

            Console.WriteLine("Generation Successful");
            Console.WriteLine("Begin Upload");
            videoUrl = await UploadToBlob(videoPath);
            Console.WriteLine("Upload Successful");
            if (videoUrl == "error")
            {
                Console.WriteLine("Error in Video Upload");
                count++;
                if (count == 4)
                {
                    return new ManimVideoResponse()
                    {
                        Url = "error",
                        NewCaption = "error"
                    };
                }
                continue;
            }
            break;
        }
        string lastSegment = videoUrl.TrimEnd('/').Split('/')[^1];
        return new ManimVideoResponse()
        {
            Url = lastSegment,
            NewCaption = manimExplanation
        };
    }

    [HttpGet("GetTranscriptFromHistory")]
    public async Task<List<TranscriptItem>> GetTranscriptFromHistory([FromQuery] string transcriptId)
    {
        isUserAnAllowedTester();
        var query = new QueryDefinition("SELECT c.transcript FROM c WHERE c.id = @transcriptId")
            .WithParameter("@transcriptId", transcriptId);

        using FeedIterator<TranscriptWrapper> resultSet = _container.GetItemQueryIterator<TranscriptWrapper>(query);
        List<TranscriptWrapper> results = new List<TranscriptWrapper>();

        while (resultSet.HasMoreResults)
        {
            FeedResponse<TranscriptWrapper> response = await resultSet.ReadNextAsync();
            results.AddRange(response);
        }

        if (results.Count == 0 || results[0].Transcript == null)
        {
            return new List<TranscriptItem>();
        }

        return results[0].Transcript;
    }

    [HttpGet("GetHistory")]
    public async Task<Dictionary<string, List<HistoryDocument>>> GetHistory([FromQuery] string userId)
    {
        isUserAnAllowedTester();
        var query = new QueryDefinition("SELECT * FROM c WHERE c.userId = @userId")
            .WithParameter("@userId", userId);

        using FeedIterator<HistoryDocument> resultSet = _container.GetItemQueryIterator<HistoryDocument>(query);
        List<HistoryDocument> results = new List<HistoryDocument>();

        while (resultSet.HasMoreResults)
        {
            FeedResponse<HistoryDocument> response = await resultSet.ReadNextAsync();
            results.AddRange(response);
        }

        // ✅ (2) Categorize documents based on Date
        var now = DateTime.UtcNow;
        var categorizedHistory = new Dictionary<string, List<HistoryDocument>>()
            {
                { "Today", new List<HistoryDocument>() },
                { "Last 7 Days", new List<HistoryDocument>() },
                { "Last Month", new List<HistoryDocument>() },
                { "Older", new List<HistoryDocument>() }
            };

        foreach (var item in results)
        {
            DateTime createdDate = DateTime.Parse(item.CreatedAt.ToString());

            if (createdDate > now.AddDays(-1))
                categorizedHistory["Today"].Add(item);
            else if (createdDate > now.AddDays(-7))
                categorizedHistory["Last 7 Days"].Add(item);
            else if (createdDate > now.AddMonths(-1))
                categorizedHistory["Last Month"].Add(item);
            else
                categorizedHistory["Older"].Add(item);
        }

        return categorizedHistory;
    }


    [HttpPost("synthesize")]
    public async Task<IActionResult> SynthesizeSpeech([FromBody] ElevenLabsSynthesizeRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Text))
            return BadRequest("Invalid request payload.");

        string apiKey = _secretsConfig.OpenAIKey;

        var ttsBody = new
        {
            model = "gpt-4o-mini-tts",
            input = request.Text,
            voice = "shimmer",
            response_format = "mp3"
        };

        var jsonPayload = System.Text.Json.JsonSerializer.Serialize(ttsBody);
        var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");

        try
        {
            var response = await httpClient.PostAsync("https://api.openai.com/v1/audio/speech", content);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                return StatusCode((int)response.StatusCode, errorBody);
            }

            var audioBytes = await response.Content.ReadAsByteArrayAsync();
            var audioBase64 = Convert.ToBase64String(audioBytes);

            // Estimate word-level timing: ~2.5 words/sec, duration proportional to char count
            var words = request.Text.Split(new[] { ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            var wordStartTimes = new double[words.Length];
            var wordEndTimes = new double[words.Length];
            double elapsed = 0.05;
            for (int i = 0; i < words.Length; i++)
            {
                // ~60ms per char + 80ms base gives natural variation without Whisper
                double dur = words[i].Length * 0.06 + 0.08;
                wordStartTimes[i] = elapsed;
                wordEndTimes[i] = elapsed + dur;
                elapsed = wordEndTimes[i] + 0.02;
            }

            return Ok(new SynthesizeResponse
            {
                AudioContent = audioBase64,
                WordStartTimes = wordStartTimes,
                WordEndTimes = wordEndTimes
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, $"Internal Server Error: {ex.Message}");
        }
    }

    [HttpPost("synthesize-stream")]
    public async Task SynthesizeSpeechStream([FromBody] ElevenLabsSynthesizeRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Text))
        {
            Response.StatusCode = 400;
            return;
        }

        string apiKey = _secretsConfig.OpenAIKey;
        var ttsBody = new
        {
            model = "gpt-4o-mini-tts",
            input = request.Text,
            voice = "nova",
            response_format = "mp3",
            instructions = "You are an enthusiastic, warm math tutor speaking directly to a student. Speak with genuine excitement about the topic — vary your pitch and pace, stress key words naturally, and sound like you truly love teaching this. Be encouraging and energetic, never monotone."
        };
        var jsonPayload = System.Text.Json.JsonSerializer.Serialize(ttsBody);

        using var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");

        var requestMsg = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/speech")
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        try
        {
            var openAiResponse = await httpClient.SendAsync(requestMsg, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);

            if (!openAiResponse.IsSuccessStatusCode)
            {
                var errBody = await openAiResponse.Content.ReadAsStringAsync();
                _logger.LogError("OpenAI TTS stream error {Status}: {Body}", openAiResponse.StatusCode, errBody);
                Response.StatusCode = (int)openAiResponse.StatusCode;
                return;
            }

            Response.ContentType = "audio/mpeg";
            Response.Headers["Cache-Control"] = "no-cache";
            Response.Headers["X-Accel-Buffering"] = "no";

            await using var stream = await openAiResponse.Content.ReadAsStreamAsync(HttpContext.RequestAborted);
            await stream.CopyToAsync(Response.Body, HttpContext.RequestAborted);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected — no-op
        }
        catch (Exception ex)
        {
            if (!Response.HasStarted)
                Response.StatusCode = 500;
            _logger.LogError(ex, "Error in synthesize-stream");
        }
    }

    // ✅ (3) POST: Upload a New Document to CosmosDB
    [HttpPost("upload")]
    public async Task<bool> UploadHistory([FromBody] UploadRequest request)
    {
        isUserAnAllowedTester();
        if (request == null || string.IsNullOrEmpty(request.UserId) || string.IsNullOrEmpty(request.Title))
        {
            Console.WriteLine("Invalid request payload.");
            return false;
        }

        var newDocument = new
        {
            id = Guid.NewGuid().ToString(),
            userId = request.UserId,
            title = request.Title,
            backgroundUrl = request.BackgroundUrl,
            createdAt = DateTime.UtcNow.ToString("o"), // ISO format
            transcript = request.Transcript != null ? request.Transcript : new List<TranscriptItem>() // ✅ New JSON field
        };

        try
        {
            await _container.CreateItemAsync(newDocument, new PartitionKey(request.UserId));
            return true;
        }
        catch (CosmosException ex)
        {
            Console.WriteLine(ex.Message);
            Console.WriteLine(ex.StatusCode);
            return false;
        }
    }

    [HttpPost("SaveUserProfile")]
    public async Task<bool> SaveUserProfile([FromBody] UserProfileRequest request)
    {
        isUserAnAllowedTester();
        var item = new
        {
            id = Guid.NewGuid().ToString(),
            userId = request.UserId,
            email = request.Email,
            nickname = request.Nickname,
            age = request.Age,
            grade = request.Grade,
            country = request.Country,
            creditsLeft = 5,
            createdAt = DateTime.UtcNow.ToString("o")
        };
        await _usersContainer.CreateItemAsync(item, new PartitionKey(request.UserId));
        return true;
    }

    [HttpGet("GetUserProfile")]
    public async Task<IActionResult> GetUserProfile([FromQuery] string userId)
    {
        try
        {
            var query = new QueryDefinition("SELECT * FROM c WHERE c.userId = @userId")
                .WithParameter("@userId", userId);
            var iterator = _usersContainer.GetItemQueryIterator<UserProfile>(query);
            var profile = (await iterator.ReadNextAsync()).FirstOrDefault();
            if (profile == null) return NotFound();
            return Ok(profile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GetUserProfile failed for userId={UserId}", userId);
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("DeductCredit")]
    public async Task<IActionResult> DeductCredit([FromQuery] string userId)
    {
        isUserAnAllowedTester();
        try
        {
            var query = new QueryDefinition("SELECT * FROM c WHERE c.userId = @userId")
                .WithParameter("@userId", userId);
            var iterator = _usersContainer.GetItemQueryIterator<UserProfile>(query);
            var profile = (await iterator.ReadNextAsync()).FirstOrDefault();
            if (profile == null) return NotFound();
            if (profile.CreditsLeft <= 0) return BadRequest("No credits left");
            var patch = new[] { PatchOperation.Increment("/creditsLeft", -1L) };
            await _usersContainer.PatchItemAsync<object>(profile.Id, new PartitionKey(userId), patch);
            return Ok(profile.CreditsLeft - 1);
        }
        catch (Exception ex)
        {
            return StatusCode(500, ex.Message);
        }
    }

    [HttpPost("RequestMoreCredits")]
    public async Task<bool> RequestMoreCredits([FromBody] CreditRequestBody request)
    {
        isUserAnAllowedTester();
        var item = new
        {
            id = Guid.NewGuid().ToString(),
            userId = request.UserId,
            email = request.Email,
            type = "creditRequest",
            status = "pending",
            requestedAt = DateTime.UtcNow.ToString("o")
        };
        await _requestsContainer.CreateItemAsync(item, new PartitionKey(request.UserId));
        return true;
    }

    [HttpPost("SaveLessonMemory")]
    public async Task<IActionResult> SaveLessonMemory([FromBody] SaveLessonMemoryRequest request)
    {
        try
        {
            var chatCompletionsOptions = new ChatCompletionsOptions { Temperature = 0f, MaxTokens = 800 };
            chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System,
                "You are a helpful assistant that extracts educational metadata from lesson transcripts."));
            chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
            $@"Given this educational lesson transcript JSON, extract:
1) A list of subtopics covered (max 8, concise labels)
2) Any quiz questions present
3) A single subject string: if this topic belongs to the Indian CBSE school syllabus, return the class, subject, and chapter (e.g. ""Class 9 Science – Chapter 9: Force and Laws of Motion""). If not, return a simple broad subject area (e.g. ""Winter Activities"", ""Classical Music"", ""Cooking"").
4) A list of ~10 related topics and keywords a student might use when searching for connected content (e.g. for Newton's laws: gravity, force, acceleration, momentum, inertia)
Return only valid JSON in this exact format: {{""subtopics"":[],""quizQuestions"":[],""subject"":"""",""relatedTopics"":[]}}

Transcript:
{request.TranscriptJson}"));

            string raw = (await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions))
                .Value.Choices.First().Message.Content ?? "{}";
            raw = Regex.Replace(raw, @"^```json\s*|\s*```$", "").Trim();

            string subtopics = "", quizQuestions = "", subject = "", relatedTopics = "";
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("subtopics", out var st))
                    subtopics = string.Join(", ", st.EnumerateArray().Select(x => x.GetString()));
                if (doc.RootElement.TryGetProperty("quizQuestions", out var qq))
                    quizQuestions = string.Join("; ", qq.EnumerateArray().Select(x => x.GetString()));
                if (doc.RootElement.TryGetProperty("subject", out var subj))
                    subject = subj.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("relatedTopics", out var rt))
                    relatedTopics = string.Join(", ", rt.EnumerateArray().Select(x => x.GetString()));
            }
            catch { }

            string doubts = (request.Doubts != null && request.Doubts.Count > 0)
                ? string.Join("; ", request.Doubts) : "none";

            string memory = $"Lesson on: {request.Topic} | Date: {DateTime.UtcNow:yyyy-MM-dd}\n"
                + $"Subject: {subject}\n"
                + $"Related topics: {relatedTopics}\n"
                + $"Subtopics covered: {subtopics}\n"
                + $"Quiz questions in lesson: {(string.IsNullOrEmpty(quizQuestions) ? "none" : quizQuestions)}\n"
                + $"Doubts raised by student: {doubts}";

            await SaveToSupermemory(request.UserId, memory, request.Topic);
            return Ok();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SaveLessonMemory failed for userId={UserId}", request.UserId);
            return StatusCode(500, ex.Message);
        }
    }

    [HttpGet("GetContextForQuery")]
    public async Task<string> GetContextRelevantToQuery([FromQuery] string query)
    {
        await loadEmbeddingsAsync();
        string context = await getContextFromVectorDB(query);
        return context;
    }

    private async Task<ManimOpenAIResponse> GenerateManimScript(string prompt, string caption, string exceptionMessage, string manimScript)
    {

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 1000
        };

        // Add messages to the ChatCompletionsOptions
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a teaching assistant who specializes in generating manim python scripts about any topic."));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
        $@"Generate a detailed Manim script in Python to visualize: {prompt} along with captions for what's happening on screen. Captions can come and go as needed. All the content must be visible in the screen. Strictly no SVG, PNG dependencies. Tex statements if any must be enclosed by $ sign. Just return the script. Nothing else. No extra words. Also make the video detailed. Remember that you don't have access to any files, so make sure the code doesn't depend on media files such as png, svg. Along with the script, return a max 3 line verbal explanation script too based on the code and current caption {caption}. The explanation should be as if a teacher is explaining the concept. Keep the explanation brief. No welcome or any intro in the explanation. Explanation should only be max 3 lines long strictly. Return the output in the following format. The last time you generated a script, exception {exceptionMessage} occured. Make sure this exception does not happen in your script. Validate once you generate the script.
            {{ ""script"": ""python script"", ""text"": ""explanation"" }}
            "));


        // Get chat completions
        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);

        // Return the response
        var reply = response.Value.Choices.First().Message.Content;
        Console.WriteLine(reply);
        var cleanedReply = Regex.Replace(reply, @"^```(?:json|python)?\s*|\s*```$", "", RegexOptions.Multiline).Trim();
        Console.WriteLine(cleanedReply);
        ManimOpenAIResponse manimOpenAIResponse = JsonSerializer.Deserialize<ManimOpenAIResponse>(cleanedReply);

        // Output the result
        Console.WriteLine($"Script: {manimOpenAIResponse.script}, Text: {manimOpenAIResponse.text}");
        string pattern = @"^```python\s*|```$";
        manimOpenAIResponse.script = Regex.Replace(manimOpenAIResponse.script, pattern, "", RegexOptions.Multiline).Trim();

        return manimOpenAIResponse;
    }

    // private async Task<string> RunManim(string scriptPath, string guidString)
    // {
    //     string outputPath = Path.Combine(Path.GetTempPath(), guidString + ".mp4");

    //     ProcessStartInfo psi = new ProcessStartInfo
    //     {
    //         FileName = "manim",
    //         Arguments = $" {scriptPath} SceneName -o {outputPath} --format=mp4",
    //         RedirectStandardOutput = true,
    //         RedirectStandardError = true,
    //         UseShellExecute = false
    //     };

    //     using (Process process = Process.Start(psi))
    //     {
    //         Console.WriteLine("Starting Manim Gen");
    //         await process.WaitForExitAsync();
    //         Console.WriteLine("Ending Manim Gen");
    //     }
    //     Console.WriteLine("Output path: " + outputPath);
    //     return outputPath;
    // }

    private async Task<string> RunManim(string scriptPath, string guidString)
    {
        string outputPath = Path.Combine(Path.GetTempPath(), guidString + ".mp4");

        ProcessStartInfo psi = new ProcessStartInfo
        {
            FileName = "manim",
            //FileName = "/usr/bin/python3", // Use the correct Python path
            //Arguments = $"-m manim {scriptPath} SceneName -o {outputPath} --format=mp4",
            Arguments = $" {scriptPath} SceneName -o {outputPath} --format=mp4",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.EnvironmentVariables["PYTHONPATH"] = "/home/girinath19/.local/lib/python3.10/site-packages";

        using (Process process = Process.Start(psi))
        {
            Console.WriteLine("Starting Manim Gen");
            process.OutputDataReceived += (sender, args) => { if (args.Data != null) Console.WriteLine("OUT: " + args.Data); };
            process.ErrorDataReceived += (sender, args) => { if (args.Data != null) Console.WriteLine("ERROR: " + args.Data); };

            //process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            await process.WaitForExitAsync();
            Console.WriteLine("Ending Manim Generation...");

            // Check exit code
            if (process.ExitCode != 0)
            {
                Console.WriteLine($"ERROR: Manim process exited with code {process.ExitCode}");
            }
            //await process.WaitForExitAsync();
            Console.WriteLine("Ending Manim Gen");
        }

        Console.WriteLine("Output path: " + outputPath);
        return outputPath;
    }


    private async Task<string> UploadToBlob(string filePath)
    {
        BlobContainerClient containerClient = _blobServiceClient.GetBlobContainerClient(_containerName);
        string blobName = Path.GetFileName(filePath);
        BlobClient blobClient = containerClient.GetBlobClient(blobName);
        try
        {
            await using FileStream stream = System.IO.File.OpenRead(filePath);
            await blobClient.UploadAsync(stream, overwrite: true);
            return blobClient.Uri.ToString();
        }
        catch (Exception e)
        {
            return "error";
        }
    }


    // private string GetYouTubeTranscript(string videoUrl)
    // {
    //     string tempFilePath = Path.GetTempFileName(); // Create a temporary file

    //     ProcessStartInfo processInfo = new ProcessStartInfo
    //     {
    //         FileName = "yt-dlp_macos", // Use full path if yt-dlp is not in the PATH
    //         Arguments = $"-o \"-\" --write-auto-sub --sub-lang en --skip-download {videoUrl}",
    //         RedirectStandardOutput = true,
    //         RedirectStandardError = true,
    //         UseShellExecute = false,
    //         CreateNoWindow = true
    //     };
    //     string transcript = "";
    //     try
    //     {
    //         using (Process process = Process.Start(processInfo))
    //         {
    //             if (process != null)
    //             {
    //                 process.WaitForExit();

    //                 tempFilePath = "/Users/girinathravichandran/Desktop/stealth/code/plato18/plato18api/-.en.vtt";
    //                 // Ensure the temporary file path is valid and accessible
    //                 if (System.IO.File.Exists("/Users/girinathravichandran/Desktop/stealth/code/plato18/plato18api/-.en.vtt")) // Use System.IO.File explicitly to avoid confusion
    //                 {
    //                     Console.WriteLine("Reading file");
    //                     // Read the temporary file
    //                     string[] jsonContent = System.IO.File.ReadAllLines(tempFilePath);
    //                     Console.WriteLine("Parsing file");
    //                     string currentLine = "";
    //                     foreach (string line in jsonContent)
    //                     {
    //                         // Skip empty lines or the "WEBVTT" header
    //                         if (string.IsNullOrWhiteSpace(line) || line.StartsWith("WEBVTT"))
    //                         {
    //                             continue;
    //                         }

    //                         // Match timestamps (e.g., "00:00:01.000 --> 00:00:02.000")
    //                         if (Regex.IsMatch(line, @"\d{2}:\d{2}:\d{2}\.\d{3} --> \d{2}:\d{2}:\d{2}\.\d{3}"))
    //                         {
    //                             //Console.WriteLine($"Timestamp: {line}");
    //                             //transcript = transcript + $"Timestamp: {line}" + ": ";
    //                         }
    //                         else
    //                         {
    //                             // Treat as caption text
    //                             if(line != currentLine){
    //                                 currentLine = line;
    //                                 string cleanedLine = Regex.Replace(line, @"<\d{2}:\d{2}:\d{2}(\.\d{1,3})?>", "");

    //                                 // Skip if the result is empty after cleaning
    //                                 if (string.IsNullOrWhiteSpace(cleanedLine))
    //                                 {
    //                                     continue;
    //                                 }
    //                                 transcript = transcript + $"{cleanedLine}" + "\n";
    //                             }
    //                         }

    //                     }

    //                     // Process the transcript
    //                     Console.WriteLine("Deleting file");

    //                     // Delete the temp file after processing
    //                     System.IO.File.Delete(tempFilePath);
    //                 }
    //                 else
    //                 {
    //                     Console.WriteLine("Temporary file was not created. Verify yt-dlp output and temp file path.");
    //                 }
    //             }
    //         }
    //     }
    //     catch (Exception ex)
    //     {
    //         Console.WriteLine($"Error: {ex.Message}");
    //     }
    //     Console.WriteLine(transcript);
    //     return transcript;
    // }

    private string GetYouTubeTranscript(string videoUrl)
    {
        string ytDlpPath = "yt-dlp_macos"; // Default for Mac
        if (!System.IO.File.Exists(ytDlpPath)) ytDlpPath = "/usr/bin/yt-dlp"; // Linux

        ProcessStartInfo processInfo = new ProcessStartInfo
        {
            FileName = ytDlpPath, // Dynamically set path
            Arguments = $"-o \"-\" --write-auto-sub --sub-lang en --skip-download {videoUrl}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        string transcript = "";
        try
        {
            using (Process process = Process.Start(processInfo))
            {
                if (process != null)
                {
                    process.WaitForExit();

                    string tempFilePath = Path.Combine(Path.GetTempPath(), "-.en.vtt");
                    if (System.IO.File.Exists(tempFilePath))
                    {
                        transcript = System.IO.File.ReadAllText(tempFilePath);
                        System.IO.File.Delete(tempFilePath);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error: {ex.Message}");
        }
        return transcript;
    }



    private async Task<ImageDescriptionResponse> GenerateImageDescriptionOpenAIHelper(string prompt, List<string> imgUrls)
    {
        using (var httpClient = new HttpClient())
        {
            foreach (string url in imgUrls)
            {// Set API key and headers
                try
                {
                    Console.WriteLine(url);
                    string description = await GetImageDescriptionOpenAI(prompt, url);
                    Console.WriteLine(description);
                    if (description != "")
                        return new ImageDescriptionResponse { Url = url, NewCaption = description };
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                    continue;
                }
            }
            return new ImageDescriptionResponse { Url = "", NewCaption = "Images are not valid" };
        }
    }

    private async Task<ImageDescriptionResponse> GenerateImageDescriptionHelper(string prompt, List<string> imgUrls)
    {

        string apiKey = _secretsConfig.AzureOpenAIKey;
        string endpoint = "https://openai-plato.openai.azure.com/openai/deployments/gpt-4/chat/completions?api-version=2024-08-01-preview"; // Replace with your endpoint
        using (var httpClient = new HttpClient())
        {
            try
            {
                string errorContent = "";

                var count = 0;
                foreach (string url in imgUrls)
                {// Set API key and headers
                    count++;
                    Console.WriteLine(count);
                    Console.WriteLine(url);
                    httpClient.DefaultRequestHeaders.Add("api-key", apiKey);
                    httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                    // Construct the JSON body for the request
                    var requestBody = $@"
                        {{
                            ""messages"": [
                                {{
                                    ""role"": ""system"",
                                    ""content"": ""You are a helpful assistant who can understand images and enhance captions for a lesson.""
                                }},
                                {{
                                    ""role"": ""user"",
                                    ""content"": [
                                        {{
                                            ""type"": ""text"",
                                            ""text"": ""{prompt.Replace("\"", "\\\"")}""
                                        }},
                                        {{
                                            ""type"": ""image_url"",
                                            ""image_url"": {{
                                                ""url"": ""{url.Replace("\"", "\\\"")}""
                                            }}
                                        }}
                                    ]
                                }}
                            ],
                            ""max_tokens"": 1000,
                            ""stream"": false
                        }}
                        ";

                    // Create the HTTP content with JSON payload
                    var content = new StringContent(requestBody, Encoding.UTF8, "application/json");

                    // Send the POST request
                    HttpResponseMessage response = await httpClient.PostAsync(endpoint, content);

                    if (response.IsSuccessStatusCode)
                    {
                        // Read and return the response content
                        var responseContentString = await response.Content.ReadAsStringAsync();
                        Console.WriteLine(responseContentString);
                        var responseJson = JsonSerializer.Deserialize<ChatResponseCustom>(responseContentString, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        Console.WriteLine(responseJson);
                        var responseContent = responseJson?.Choices?.FirstOrDefault()?.Message.Content;
                        return new ImageDescriptionResponse { Url = url, NewCaption = responseContent ?? "" };
                    }
                    else
                    {
                        if (response.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            Console.WriteLine("Too manhy requests");
                            return new ImageDescriptionResponse { Url = "error", NewCaption = $"Error: {errorContent}" };
                        }
                        errorContent = await response.Content.ReadAsStringAsync();
                        Console.WriteLine("Error occured: " + errorContent);
                        continue;
                    }
                }
                return new ImageDescriptionResponse { Url = "error", NewCaption = $"Error: {errorContent}" };
            }
            catch (Exception ex)
            {
                return new ImageDescriptionResponse { Url = "", NewCaption = $"Exception: {ex.Message}" };
            }
        }
    }

    private async Task<string> CallOpenAPIForDallEPrompt(string topic)
    {

        var chatCompletionsOptions = new ChatCompletionsOptions
        {
            Temperature = 0.001f,
            MaxTokens = 1000
        };

        // Add messages to the ChatCompletionsOptions
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.System, "You are a prompt helper to create prompts for me to call dalle to generate images."));
        chatCompletionsOptions.Messages.Add(new ChatMessage(ChatRole.User,
        $@"
            give me a clear prompt to send to dalle to get a dark background image for the topic {topic}. I want this image to be in the background in an unobtrusive way so that the teacher can teach in the foreground with a different whiteboard. The purpose of this image is to send the mood and make learning immersive. Add as many details as possible in the prompt to make it clear to dalle. Make sure your prompt does not get rejected by dalle by content filter by remembering the below:
            To avoid content filter failures when generating images, avoid explicitly naming historical or political figures, as AI models often restrict depictions of real personalities. Instead, describe their role or era in broader terms. Be cautious with references to weapons, violence, and combat—phrasing them in a way that emphasizes resilience or strategy rather than direct action. Steer clear of graphic or sensitive topics like death, injury, or suffering, and reframe violent or war-related scenes to focus on planning, unity, or historical ambiance. 
            Avoid politically charged or religious themes, keeping descriptions neutral and inclusive. Refrain from suggestive, explicit, or adult content by focusing on elegance, professionalism, or artistic interpretation. To prevent unwanted text in images, explicitly state, “No text, symbols, or letters should appear in the image,” and clarify that surfaces, books, or signs should remain blank. When describing military or law enforcement topics, emphasize community service and security rather than arrests or conflict. 
            Instead of requesting literal replications of real-world events, frame them as artistic, conceptual, or stylized representations
            "));


        // Get chat completions
        var response = await _openAiClient.GetChatCompletionsAsync("gpt-5", chatCompletionsOptions);

        // Return the response
        var reply = response.Value.Choices.First().Message.Content;
        reply = reply + "\n Don't ask any follow up questions. Just return the image";
        return reply;
    }
    
    /* 
    uncomment for tagging and upserting qdrant vectors for elo based updates

    // private async Task<IReadOnlyList<(string ConceptId, double Score)>> TagAsync(
    //     string embedDeployment, string text, int topK = 3)
    // {
    //     // Embed the question
    //     var qEmbRes = await _openAiClient.GetEmbeddingsAsync(_embDeploy, new EmbeddingsOptions(text));
    //     var qVec = qEmbRes.Value.Data[0].Embedding.ToArray();

    //     // Vector search
    //     var hits = await _qdrant.SearchAsync(
    //         Collection,
    //         vector: qVec,
    //         limit: (ulong)TopK
    //         //WithPayloadSelector: true
    //     );
    //     // Convert to your desired format (string, double)
    //     var result = hits.Select(h =>
    //     {
    //         // h.Id can be .Id.ToString() or .Id.Num/string depending on your Qdrant SDK version
    //         var id = h.Id.HasNum ? h.Id.Num.ToString() : h.Id.Uuid ?? h.Id.ToString();
    //         double score = h.Score;
    //         return (ConceptId: id, Score: score);
    //     }).ToList();

    //     return result;
    // }

    // private async Task UpsertItemVectorAsync(
    // string itemsCollection, string embedDeployment,
    // Guid itemId, string itemText, Guid[] conceptIds, double difficulty)
    // {
    //     var vec = await _openAiClient.GetEmbeddingsAsync(embedDeployment, new EmbeddingsOptions(itemText));
    //     var vectorFloat = vec.Value.Data[0].Embedding.ToArray(); // ReadOnlyMemory<float> -> float[]
    //     var vector = new Vector();
    //     vector.Data.AddRange(vectorFloat);   // vec is float[]

    //     var vectors = new Vectors { Vector = vector };
    //     var points = new List<PointStruct>();
    //     var list = new ListValue();
    //     foreach (var c in conceptIds)
    //     {
    //         list.Values.Add(c.ToString());
    //     }
    //     Console.WriteLine("list of values {0}",list.Values.ToString());
    //     points.Add(new PointStruct
    //     {
    //         Id = new PointId { Uuid = itemId.ToString() },
    //         Vectors = vectors,
    //         Payload = 
    //         {
    //             ["item_id"] = itemId.ToString(),
    //             ["concept_ids"] = new Value{ ListValue = list },
    //             ["difficulty"] = difficulty
    //         }
    //     });
    //     await _qdrant.UpsertAsync(ConceptsCollection, points);
    // }
    */
    // ------------- helpers -------------
    static async Task<int> GetEmbeddingDimAsync(OpenAIClient aoai, string deploy)
    {
        // Get a sample embedding to infer dimension
        var probe = await aoai.GetEmbeddingsAsync(deploy, new EmbeddingsOptions("dimension probe"));
        return probe.Value.Data[0].Embedding.Count;
    }

    static async Task EnsureCollectionAsync(QdrantClient qc, string name, int dim)
    {
        var exists = await qc.CollectionExistsAsync(name);
        if (!exists)
        {
            await qc.CreateCollectionAsync(name, new VectorParams
            {
                Size = (uint)dim,
                Distance = Distance.Cosine
            });
        }
    }

    static async Task<bool> IsCollectionEmptyAsync(QdrantClient qc, string name)
    {
        var info = await qc.GetCollectionInfoAsync(name);
        return info?.PointsCount is null or 0;
    }

    static List<PdfChunk> ReadJsonlChunks(string path)
    {
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var list = new List<PdfChunk>();
        foreach (var line in System.IO.File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            list.Add(JsonSerializer.Deserialize<PdfChunk>(line, opts)!);
        }
        return list;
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

public class ChatResponseCustom
{
    public List<Choice> Choices { get; set; }
}

public class Choice
{
    public Message Message { get; set; }
}

public class Message
{
    public string Content { get; set; }
}

public class YouTubeResponse
{
    public Item[] Items { get; set; }
}

public class Item
{
    public Id Id { get; set; }
    public Snippet Snippet { get; set; }
    public Status Status { get; set; }
}

public class Id
{
    public string VideoId { get; set; }
}

public class Snippet
{
    public string Title { get; set; }
    public string Description { get; set; }
}

public class Status
{
    public bool Embeddable { get; set; }
    public string PrivacyStatus { get; set; }
}

public class ShortVideoResponse
{
    public string NewCaption { get; set; }
    public string VideoId { get; set; }
}

public class ImageDescriptionResponse
{
    public string Url { get; set; }
    public string NewCaption { get; set; }
}

public class ManimVideoResponse
{
    public string Url { get; set; }
    public string NewCaption { get; set; }
}

public class ManimOpenAIResponse
{
    public string script { get; set; }
    public string text { get; set; }
}

public class YouTubeSearchResponse
{
    public List<YouTubeSearchItem> Items { get; set; }
}

// Represents each search result item (video)
public class YouTubeSearchItem
{
    public YouTubeVideoId Id { get; set; }

    public YouTubeSnippet Snippet { get; set; }
}

// Contains the video ID (nested under "id" in JSON)
public class YouTubeVideoId
{
    public string VideoId { get; set; }
}

// Contains video details (title, description)
public class YouTubeSnippet
{
    public string Title { get; set; }

    public string Description { get; set; }
}

public class YouTubeVideoResponse
{
    public List<YouTubeVideoItem> Items { get; set; }
}

public class YouTubeVideoItem
{
    public string Id { get; set; }

    public YouTubeVideoStatus Status { get; set; }

    public YouTubeSnippet Snippet { get; set; }
}

public class YouTubeVideoStatus
{
    public bool Embeddable { get; set; }

    public string PrivacyStatus { get; set; }
}

public class UploadRequest
{
    public string UserId { get; set; }
    public string Title { get; set; }
    public string BackgroundUrl { get; set; }
    public List<TranscriptItem> Transcript { get; set; }
}

public class HistoryDocument
{
    public string Id { get; set; }
    public string UserId { get; set; }
    public string Title { get; set; }
    public string BackgroundUrl { get; set; }
    public string CreatedAt { get; set; }
    //public List<TranscriptItem> Transcript { get; set; }
}

// ✅ Model for JSON Field inside CosmosDB Document
public class TranscriptItem
{
    public string Text { get; set; }
    public string Module { get; set; }
    public string? Url { get; set; }
    public string? Answer { get; set; }
    public string? Options { get; set; }
    // mathSketch fields
    [JsonPropertyName("id")]
    public string? Id { get; set; }
    [JsonPropertyName("diagramId")]
    public string? DiagramId { get; set; }
    [JsonPropertyName("sketchType")]
    public string? SketchType { get; set; }
    [JsonPropertyName("layout")]
    public string? Layout { get; set; }
    [JsonPropertyName("data")]
    public JsonElement? Data { get; set; }
    [JsonPropertyName("animation")]
    public JsonElement? Animation { get; set; }
    [JsonPropertyName("bottomPanel")]
    public JsonElement? BottomPanel { get; set; }
}

public class TranscriptWrapper
{
    public List<TranscriptItem> Transcript { get; set; }
}


public class ElevenLabsSynthesizeRequest
{
    [JsonPropertyName("text")]
    public string Text { get; set; }

    [JsonPropertyName("voiceId")]
    public string? VoiceId { get; set; }
}

public class SynthesizeResponse
{
    [JsonPropertyName("audioContent")]
    public string AudioContent { get; set; }

    [JsonPropertyName("wordStartTimes")]
    public double[] WordStartTimes { get; set; }

    [JsonPropertyName("wordEndTimes")]
    public double[] WordEndTimes { get; set; }
}

public class ElevenLabsResponse
{
    [JsonPropertyName("audio_base64")]
    public string AudioBase64 { get; set; }

    [JsonPropertyName("alignment")]
    public ElevenLabsAlignment Alignment { get; set; }
}

public class ElevenLabsAlignment
{
    [JsonPropertyName("characters")]
    public List<string> Characters { get; set; }

    [JsonPropertyName("character_start_times_seconds")]
    public List<double> CharacterStartTimesSeconds { get; set; }

    [JsonPropertyName("character_end_times_seconds")]
    public List<double> CharacterEndTimesSeconds { get; set; }
}

public class ImageList
{
    public List<ImageData>? data { get; set; }
}
public class ImageData
{
    public string? url { get; set; }
}
public class PdfChunk
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("pageStart")] public int PageStart { get; set; }
    [JsonPropertyName("pageEnd")] public int PageEnd { get; set; }
}

public class ImageResponse
{
    public List<Candidate>? candidates { get; set; }
}

public class Candidate
{
    public Content? content { get; set; }
    public string? finishReason { get; set; }
    public int index { get; set; }
}

public class Content
{
    public List<Part>? parts { get; set; }
    public string? role { get; set; }
}

public class Part
{
    public InlineData? inlineData { get; set; }
}

public class InlineData
{
    public string? mimeType { get; set; }
    public string? data { get; set; }
}

public class UserProfile
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("userId")] public string UserId { get; set; } = "";
    [JsonPropertyName("email")] public string Email { get; set; } = "";
    [JsonPropertyName("nickname")] public string Nickname { get; set; } = "";
    [JsonPropertyName("age")] public string Age { get; set; } = "";
    [JsonPropertyName("grade")] public string Grade { get; set; } = "";
    [JsonPropertyName("country")] public string Country { get; set; } = "";
    [JsonPropertyName("creditsLeft")] public int CreditsLeft { get; set; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
}

public class UserProfileRequest
{
    public string UserId { get; set; } = "";
    public string Email { get; set; } = "";
    public string Nickname { get; set; } = "";
    public string Age { get; set; } = "";
    public string Grade { get; set; } = "";
    public string Country { get; set; } = "";
}

public class CreditRequestBody
{
    public string UserId { get; set; } = "";
    public string Email { get; set; } = "";
}

public class SaveLessonMemoryRequest
{
    public string UserId { get; set; } = "";
    public string Topic { get; set; } = "";
    public string TranscriptJson { get; set; } = "";
    public List<string> Doubts { get; set; } = new List<string>();
}

public class DoubtTranscriptRequest
{
    public string TranscriptCovered { get; set; } = "";
    public string TranscriptLeft { get; set; } = "";
}

public class GetImageRequest
{
    public string TranscriptCovered { get; set; } = "";
    public string UrlsCovered { get; set; } = "[]";
}

public class GetShortVideosRequest
{
    public string UrlsCovered { get; set; } = "[]";
}

