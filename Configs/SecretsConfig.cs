namespace Plato18Api.Configs
{
    public class SecretsConfig
    {
        public string TtsApiKey { get; }
        public string OpenAIKey { get; }
        public string AzureOpenAIKey { get; }
        public string GoogleSearchKey { get; }
        public string GoogleVideoSearchKey { get; }
        public string DallEKey { get; }
        public string FalAiKey { get; }
        public string ElevenLabsApiKey { get; }
        public string SupermemoryApiKey { get; }

        public SecretsConfig(string ttsApiKey, string openAiApiKey, string azureOpenAiKey, string googleSearchKey, string googleVideoKey, string dallEKey, string falAiKey, string elevenLabsApiKey, string supermemoryApiKey)
        {
            TtsApiKey = ttsApiKey;
            OpenAIKey = openAiApiKey;
            GoogleSearchKey = googleSearchKey;
            GoogleVideoSearchKey = googleVideoKey;
            DallEKey = dallEKey;
            AzureOpenAIKey = azureOpenAiKey;
            FalAiKey = falAiKey;
            ElevenLabsApiKey = elevenLabsApiKey;
            SupermemoryApiKey = supermemoryApiKey;
        }
    }
}