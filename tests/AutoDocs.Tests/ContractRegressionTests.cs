using AutoDocs.Application.Services;
using AutoDocs.Core.Analysis;
using AutoDocs.Core.Comparison;
using AutoDocs.Core.Generation;
using AutoDocs.Core.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AutoDocs.Tests;

public class ContractRegressionTests
{
    private static readonly Lazy<MetadataReference[]> References = new(CreateReferences);

    private static MetadataReference[] CreateReferences()
    {
        var frameworkDirectories = new[]
        {
            Path.GetDirectoryName(typeof(object).Assembly.Location)!,
            Path.GetDirectoryName(typeof(Microsoft.AspNetCore.Mvc.ControllerBase).Assembly.Location)!
        };

        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in frameworkDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.dll"))
            {
                using var stream = File.OpenRead(path);
                using var image = new System.Reflection.PortableExecutable.PEReader(stream);
                if (image.HasMetadata)
                    paths.TryAdd(Path.GetFileName(path), path);
            }
        }

        return paths.Values.Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
    }

    private static async Task<ApiDescription> Analyze(string code)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("Fixture", LanguageNames.CSharp)
            .WithMetadataReferences(References.Value)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        project = project.AddDocument("Fixture.cs", "using Microsoft.AspNetCore.Mvc;\n" + code).Project;
        return await new ProjectAnalyzer().AnalyzeAsync(project);
    }

    private static async Task<ApiDescription> Read(string json)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, json);
            return await new OpenApiReader().ReadAsync(path);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MvcRoutesAndBindingsMatchThePublicContract()
    {
        var api = await Analyze("""
            [Route("api/[controller]")]
            public class ItemsController : ControllerBase
            {
                [HttpPatch("{id}")] public IActionResult Patch(int id) => Ok();
                [HttpGet("/health")][HttpGet("~/other")][HttpGet("one")][HttpGet("two")]
                public IActionResult Get([FromHeader(Name="X-Client")] string client,
                    [FromServices] System.IServiceProvider service) => Ok();
                [NonAction][HttpGet("helper")] public IActionResult Helper() => Ok();
            }
            """);
        Assert.Equal(5, api.Endpoints.Count);
        Assert.Contains(api.Endpoints, e => e.Key == "PATCH /api/Items/{id}");
        foreach (var path in new[] { "/health", "/other", "/api/Items/one", "/api/Items/two" })
        {
            var endpoint = Assert.Single(api.Endpoints, e => e.Route == path);
            var header = Assert.Single(endpoint.Parameters);
            Assert.Equal("X-Client", header.Name);
            Assert.Equal(ParameterSource.Header, header.Source);
        }
        var read = await Read(await new OpenApiGenerator().GenerateAsync(api));
        Assert.Empty(new ApiComparer().Compare(read, api));
    }

    [Fact]
    public async Task AcceptVerbsProducesSeparateOperationsAndIgnoresNonControllers()
    {
        var api = await Analyze("""
            [NonController]
            public class HiddenController { [HttpGet("/hidden")] public int Get() => 0; }
            [Controller, Route("items")]
            public class Catalog
            {
                [AcceptVerbs("GET", "POST", Route = "search")] public int Search() => 1;
            }
            """);
        Assert.Equal(new[] { "GET /items/search", "POST /items/search" }, api.Endpoints.Select(e => e.Key).Order());
        var docs = await Read(await new OpenApiGenerator().GenerateAsync(api));
        Assert.Empty(new ApiComparer().Compare(docs, api));
        Assert.Single(new ApiComparer().Compare(docs, api with { Endpoints = api.Endpoints.Take(1).ToList() }));
    }

    [Fact]
    public async Task DerivedControllerIncludesInheritedAndOverriddenActions()
    {
        const string code = """
            [Route("api/[controller]")]
            public abstract class ResourceBase : ControllerBase
            {
                [HttpGet("{id}")] public int Get(int id) => id;
                [HttpPost] public virtual int Add() => 1;
                [NonAction][HttpDelete] public virtual int Helper() => 0;
            }
            public class BooksController : ResourceBase
            {
                public override int Add() => 2;
                public override int Helper() => 3;
            }
            """;
        var current = await Analyze(code);
        Assert.Equal(new[] { "GET /api/Books/{id}", "POST /api/Books" }, current.Endpoints.Select(e => e.Key).Order());
        var baseline = await Read(await new OpenApiGenerator().GenerateAsync(current));
        Assert.Empty(new ApiComparer().Compare(baseline, current));
        var changed = await Analyze(code.Replace("[HttpGet", "[HttpPut"));
        Assert.Equal(2, new ApiComparer().Compare(baseline, changed).Count);
    }

    [Theory]
    [InlineData("public record Input([System.ComponentModel.DataAnnotations.StringLength(20, MinimumLength = 2)] string Name);")]
    [InlineData("public class Input { [System.ComponentModel.DataAnnotations.MinLength(2), System.ComponentModel.DataAnnotations.MaxLength(20)] public string Name {get; set;} = string.Empty; }")]
    public async Task ChangedStringValidationIsDetected(string declaration)
    {
        const string controller = """
            [Route("items")] public class ItemsController : ControllerBase
            {
                [HttpPost] public Input Save([FromBody] Input item) => item;
            }
            """;
        var initial = await Analyze(declaration + controller);
        var docs = await Read(await new OpenApiGenerator().GenerateAsync(initial));
        var schema = Assert.Single(docs.Components!.Schemas!).Value.Properties!["name"];
        Assert.Equal(2, schema.MinLength);
        Assert.Equal(20, schema.MaxLength);
        Assert.Empty(new ApiComparer().Compare(docs, initial));
        var changed = await Analyze(declaration.Replace("20", "40") + controller);
        Assert.Equal(2, new ApiComparer().Compare(docs, changed).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("wrong.txt")]
    public void ProjectValidationRejectsIncorrectInput(string path)
    {
        Assert.Throws<ArgumentException>(() => ProjectInput.Resolve(path));
    }

    [Theory]
    [InlineData("int Age", "string Age")]
    [InlineData("string? Email", "string Email")]
    [InlineData("int Age", "int Age, string? Phone")]
    public async Task NestedDtoChangesAreDetectedAfterRoundTrip(string before, string after)
    {
        const string code = """
            public record Contact(FIELDS);
            public record Person(Contact[] Contacts, Person? Parent);
            [Route("people")] public class PeopleController : ControllerBase {
                [HttpPost] public Person Save([FromBody] Person value) => value;
            }
            """;
        var initial = await Analyze(code.Replace("FIELDS", before));
        var docs = await Read(await new OpenApiGenerator().GenerateAsync(initial));
        var comparer = new ApiComparer();
        Assert.Empty(comparer.Compare(docs, initial));
        var changes = comparer.Compare(docs, await Analyze(code.Replace("FIELDS", after)));
        Assert.Contains(changes, d => d.Kind == DiscrepancyKind.ParameterTypeChanged);
        Assert.Contains(changes, d => d.Kind == DiscrepancyKind.ResponseTypeChanged);
    }

    [Fact]
    public async Task CompilationErrorsPreventSuccessfulAnalysis()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Analyze("public class Bad { public int Value => MissingSymbol; }"));
        Assert.Contains("CS0103", error.Message);
        Assert.Contains("MissingSymbol", error.Message);
    }

    [Fact]
    public async Task OperationParameterOverridesPathParameterAndRetainsOthers()
    {
        var api = await Read("""
            {"openapi":"3.0.3","info":{"title":"T","version":"1"},"paths":{"/a/{id}":{
              "parameters":[{"name":"id","in":"path","required":true,"schema":{"type":"integer"}},
                            {"name":"q","in":"query","schema":{"type":"string"}}],
              "get":{"parameters":[{"name":"q","in":"query","schema":{"type":"boolean"}}],
              "responses":{"200":{"description":"OK"}}}}}}
            """);
        var parameters = Assert.Single(api.Endpoints).Parameters;
        Assert.Equal(2, parameters.Count);
        Assert.Contains(parameters, p => p.Name == "id" && p.Source == ParameterSource.Route);
        Assert.Contains(parameters, p => p.Name == "q" && p.Type == "bool");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedPublicationPreservesPreviousOutput(bool directoryCollision)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var json = Path.Combine(root.FullName, "openapi.json");
            var markdown = Path.Combine(root.FullName, "API.md");
            File.WriteAllText(json, "previous");
            if (directoryCollision) Directory.CreateDirectory(markdown);
            using (var output = new DocumentOutput(root.FullName))
            {
                File.WriteAllText(output.Stage("openapi.json"), "new");
                var stage = output.Stage("API.md");
                if (directoryCollision) File.WriteAllText(stage, "new");
                Assert.ThrowsAny<IOException>(output.Commit);
            }
            Assert.Equal("previous", File.ReadAllText(json));
            Assert.Equal(directoryCollision, Directory.Exists(markdown));
            Assert.False(File.Exists(markdown));
            Assert.Empty(root.GetFileSystemInfos(".autodocs*"));
        }
        finally { root.Delete(true); }
    }
}

