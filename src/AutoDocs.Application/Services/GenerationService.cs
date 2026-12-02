using System.Diagnostics;
using AutoDocs.Application.Models;
using AutoDocs.Core.Analysis;
using AutoDocs.Core.Generation;

namespace AutoDocs.Application.Services;

public class GenerationService
{
    private readonly ProjectAnalyzer _analyzer;
    private readonly OpenApiGenerator _openApiGenerator;
    private readonly MarkdownGenerator _markdownGenerator;

    public GenerationService(
        ProjectAnalyzer analyzer,
        OpenApiGenerator openApiGenerator,
        MarkdownGenerator markdownGenerator)
    {
        _analyzer = analyzer;
        _openApiGenerator = openApiGenerator;
        _markdownGenerator = markdownGenerator;
    }

    public async Task<GenerationResult> GenerateAsync(
        GenerationRequest request)
    {
        var stopwatch = Stopwatch.StartNew();

        var projectPath = ProjectInput.Resolve(request.ProjectPath);

        if (!Enum.IsDefined(request.Format))
        {
            throw new ArgumentException(
                "Неподдерживаемый формат документации.");
        }

        var outputDirectory =
            string.IsNullOrWhiteSpace(request.OutputDirectory)
                ? Path.Combine(
                    Path.GetDirectoryName(projectPath)!,
                    "docs")
                : Path.GetFullPath(request.OutputDirectory);

        if (File.Exists(outputDirectory))
            throw new IOException($"Путь для сохранения указывает на файл: {outputDirectory}");

        var api = await _analyzer.AnalyzeAsync(projectPath);

        using var output = new DocumentOutput(outputDirectory);

        string? openApiPath = null;
        string? markdownPath = null;

        if (request.Format is GenerationFormat.OpenApi
            or GenerationFormat.Both)
        {
            openApiPath = Path.Combine(
                outputDirectory,
                "openapi.json");

            var json = await _openApiGenerator.GenerateAsync(api);

            await File.WriteAllTextAsync(output.Stage("openapi.json"), json);
        }

        if (request.Format is GenerationFormat.Markdown
            or GenerationFormat.Both)
        {
            markdownPath = Path.Combine(
                outputDirectory,
                "API.md");

            _markdownGenerator.Generate(api, output.Stage("API.md"));
        }

        output.Commit();
        stopwatch.Stop();

        return new GenerationResult(
            api,
            outputDirectory,
            openApiPath,
            markdownPath,
            stopwatch.Elapsed);
    }
}

