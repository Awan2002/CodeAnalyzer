using System.Net.Http.Json;
using System.Text.Json;
using CodeAnalyzer.DTO;
using GenerativeAI;
using Google.Protobuf;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Configuration;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace CodeAnalyzer;

public class Solve
{
    private List<CodeChunk> AllChunks = [];

    private readonly string _googleApiKey;
    private readonly string _qdrantUrl;
    private readonly string _qdrantCollectionName;
    private readonly string _embeddingModel;
    private readonly uint _vectorDimension;
    private readonly string _projectPath;

    public Solve(IConfiguration configuration)
    {
        _qdrantUrl = "http://localhost:6333";
        _qdrantCollectionName = "my_code_debugger";
        _embeddingModel = "models/text-embedding-004";
        _vectorDimension = 768;
        _projectPath = configuration["ProjectPath"];
        _googleApiKey = configuration["GOOGLE_API_KEY"];
    }
    public async Task ProcessProject()
    {
        FillAllChunks(_projectPath);
        
        var geminiClient = new GenerativeModel(apiKey: _googleApiKey, model: _embeddingModel);
        var qdrantClient = new QdrantClient("localhost", 6334);

        await SetupQdrantCollectionAsync(qdrantClient);

        await IndexCodeChunksAsync(geminiClient, qdrantClient);
        
        Console.WriteLine("\n--- Performing Search ---");
        string searchQuery = "Give me some part of code!";
        
        await SearchAsync(geminiClient, qdrantClient, searchQuery);
        
        Console.WriteLine("\nApplication finished.");
    }
    private void FillAllChunks(string projectPath)
    {
        if (!Directory.Exists(projectPath))
        {
            Console.WriteLine($"Directory {projectPath} does not exist.");
            return;
        }
        var files = Directory.GetFiles(projectPath, "*.cs", SearchOption.AllDirectories);

        foreach (var file in files)
        {
            try
            {
                var content = File.ReadAllText(file);
                var chunks = ParseCodeToChunks(content, file);
                AllChunks.AddRange(chunks);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error processing file {file}: {ex.Message}");
            }
        }
        
        Console.WriteLine($"Successfully processed {AllChunks.Count} chunks from {files.Length} files.");
    }

    private IEnumerable<CodeChunk> ParseCodeToChunks(string content, string filePath)
    {
        var chunks = new List<CodeChunk>();
        var tree = CSharpSyntaxTree.ParseText(content);
        var root = tree.GetRoot();

        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>();

        foreach (var classDeclaration in classes)
        {
            chunks.Add(new CodeChunk
            {
                Id = Guid.NewGuid().ToString(),
                File = filePath,
                Name = classDeclaration.Identifier.Text,
                Type = "Class",
                Code = classDeclaration.ToFullString()
            });

            var methods = classDeclaration.DescendantNodes().OfType<MethodDeclarationSyntax>();
            foreach (var method in methods)
            {
                chunks.Add(new CodeChunk
                {
                    Id = Guid.NewGuid().ToString(),
                    File = filePath,
                    Name = method.Identifier.Text,
                    Type = "Method",
                    Code = method.ToFullString()
                });
            }
        }

        return chunks;
    }
    
    private async Task SetupQdrantCollectionAsync(QdrantClient qdrantClient)
    {
        Console.WriteLine("Setting up Qdrant collection...");
        var collectionsResponse = await qdrantClient.CollectionExistsAsync(_qdrantCollectionName);

        if (!collectionsResponse)
        {
            await qdrantClient.CreateCollectionAsync(
                collectionName: _qdrantCollectionName,
                vectorsConfig: new VectorParams
                {
                    Size = _vectorDimension,
                    Distance = Distance.Cosine
                });
            Console.WriteLine($"Collection '{_qdrantCollectionName}' created successfully.");
        }
        else
        {
            Console.WriteLine($"Collection '{_qdrantCollectionName}' already exists.");
        }
    }
    
    /// Generates embeddings for code chunks and upserts them into Qdrant.
    private async Task IndexCodeChunksAsync(GenerativeModel geminiClient, QdrantClient qdrantClient)
    {
        Console.WriteLine("\n--- Indexing Code Chunks ---");
        var pointsToUpsert = new List<PointStruct>();

        foreach (var chunk in AllChunks)
        {
            Console.WriteLine($"Generating embedding for: {chunk.Name}...");
            
            // Generate the embedding for the code content.
            var embeddingResponse = await GetEmbeddingAsync(chunk.Code);

            // Create a "Point" for Qdrant. This includes the vector and the original data (payload).
            var point = new PointStruct
            {
                Id = new PointId
                {
                    Uuid = chunk.Id
                },
                Vectors = embeddingResponse.ToArray(), // The vector itself
                Payload = // The associated data we want to retrieve later
                {
                    { "fileName", chunk.Name },
                    { "code", chunk.Code }
                }
            };
            pointsToUpsert.Add(point);
        }

        // Upsert all points to Qdrant in a single batch operation.
        await qdrantClient.UpsertAsync(_qdrantCollectionName, pointsToUpsert, wait: true);
        Console.WriteLine($"{pointsToUpsert.Count} code chunks indexed successfully.");
    }
    
    /// Takes a search query, generates its embedding, and finds the most similar code chunks in Qdrant.
    private async Task SearchAsync(GenerativeModel geminiClient, QdrantClient qdrantClient, string query)
    {
        Console.WriteLine($"Searching for: '{query}'");

        // 1. Generate an embedding for the search query.
        var queryEmbeddingResponse = await GetEmbeddingAsync(query);

        // 2. Search Qdrant for the most similar vectors.
        var searchResults = await qdrantClient.SearchAsync(
            collectionName: _qdrantCollectionName,
            vector: queryEmbeddingResponse.ToArray(),
            limit: 3 // Get the top 3 results
        );

        // 3. Display the results.
        if (searchResults.Any())
        {
            Console.WriteLine("Found relevant code snippets:");
            foreach (var result in searchResults)
            {
                Console.WriteLine("---------------------------------");
                Console.WriteLine($"Score: {result.Score:F4}"); // Score indicates similarity
                Console.WriteLine($"File: {result.Payload["fileName"]}");
                Console.WriteLine("Code:");
                Console.WriteLine(result.Payload["code"]);
                Console.WriteLine("---------------------------------");
            }
        }
        else
        {
            Console.WriteLine("No relevant code snippets found.");
        }
    }
    
    private async Task<List<float>> GetEmbeddingAsync(string input)
    {
        using var http = new HttpClient();
        var request = new
        {
            model = _embeddingModel, // or "models/text-embedding-004" if enabled
            content = new
            {
                parts = new[]
                {
                    new { text = input }
                }
            }
        };

        var response = await http.PostAsJsonAsync(
            $"https://generativelanguage.googleapis.com/v1beta/models/text-embedding-004:embedContent?key={_googleApiKey}",
            request
        );

        response.EnsureSuccessStatusCode();

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var values = result
            .GetProperty("embedding")
            .GetProperty("values")
            .EnumerateArray()
            .Select(v => v.GetSingle())
            .ToList();

        return values;
    }
}