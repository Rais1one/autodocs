using AutoDocs.Core.Model;
using AutoDocs.Core.Normalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.MSBuild;

namespace AutoDocs.Core.Analysis;

public class ProjectAnalyzer
{
    public async Task<ApiDescription> AnalyzeAsync(string projectPath)
    {
        using var workspace = MSBuildWorkspace.Create();
        var project = await workspace.OpenProjectAsync(projectPath);
        var failures = workspace.Diagnostics.Where(d => d.Kind == WorkspaceDiagnosticKind.Failure);
        if (failures.Any())
            throw new InvalidOperationException(string.Join(Environment.NewLine, failures.Select(d => d.Message)));
        return await AnalyzeAsync(project);
    }

    public async Task<ApiDescription> AnalyzeAsync(Project project)
    {
        var compilation = await project.GetCompilationAsync()
            ?? throw new InvalidOperationException("Не удалось получить компиляцию проекта.");
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0)
            throw new InvalidOperationException("Ошибки компиляции:" + Environment.NewLine +
                string.Join(Environment.NewLine, errors.Select(d => d.ToString())));

        var endpoints = new List<Endpoint>();
        var schemas = new DtoSchemas();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = await tree.GetRootAsync();
            foreach (var declaration in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var controller = model.GetDeclaredSymbol(declaration) as INamedTypeSymbol;
                if (controller is null || controller.IsAbstract || controller.DeclaredAccessibility != Accessibility.Public ||
                    controller.ContainingType is not null || controller.IsGenericType || !IsController(controller) || !seen.Add(controller))
                    continue;
                var prefixes = ControllerPrefixes(controller);
                var name = controller.Name.EndsWith("Controller", StringComparison.OrdinalIgnoreCase)
                    ? controller.Name[..^"Controller".Length] : controller.Name;
                foreach (var method in ControllerMethods(controller))
                {
                    if (method.MethodKind != MethodKind.Ordinary || method.IsStatic || method.IsGenericMethod || method.DeclaredAccessibility != Accessibility.Public)
                        continue;
                    var hierarchy = OverrideChain(method).ToList();
                    if (hierarchy.SelectMany(MvcAttributes).Any(a => a.AttributeClass!.Name == "NonActionAttribute")) continue;
                    var attributes = hierarchy.Select(m => MvcAttributes(m).ToList())
                        .FirstOrDefault(list => list.Any(IsRouteProvider));
                    if (attributes is null) continue;
                    var routes = attributes.Where(a => a.AttributeClass!.Name == "RouteAttribute").Select(Template).ToList();
                    var xml = XmlDocumentationReader.Read(method);
                    var responseAttributes = hierarchy.SelectMany(MvcAttributes)
                        .Where(a => a.AttributeClass!.Name == "ProducesResponseTypeAttribute");
                    var responses = Responses(method, responseAttributes, schemas);
                    var location = method.Locations[0].GetLineSpan();
                    foreach (var (verb, template) in HttpOperations(attributes))
                    {
                        IEnumerable<string> templates = template.Length == 0 && routes.Count > 0 ? routes : [template];
                        var paths = from prefix in prefixes from suffix in templates select Combine(prefix, suffix);
                        foreach (var path in paths.Distinct())
                        {
                            var route = RouteNormalizer.Normalize(path.Replace("[controller]", name)
                                .Replace("[action]", method.Name));
                            var parameters = new List<Parameter>();
                            foreach (var parameter in method.Parameters)
                            {
                                var binding = ParameterFor(parameter, route, schemas, XmlDocumentationReader.GetParameter(xml, parameter.Name));
                                if (binding is not null) parameters.Add(binding);
                            }
                            endpoints.Add(new Endpoint(verb, route, $"{verb.ToString().ToUpperInvariant()} {route}",
                                parameters, responses, XmlDocumentationReader.GetSummary(xml), XmlDocumentationReader.GetReturns(xml),
                                location.Path, location.StartLinePosition.Line + 1));
                        }
                    }
                }
            }
        }
        var duplicate = endpoints.GroupBy(e => e.Key).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Обнаружены эндпоинты с одинаковым ключом: {duplicate.Key}." +
                Environment.NewLine + string.Join(Environment.NewLine, duplicate.Select(e => $"{e.FilePath}:{e.Line}")));
        return new ApiDescription(project.Name, "v1", endpoints) { Components = schemas.Components };
    }

    private static IEnumerable<IMethodSymbol> ControllerMethods(INamedTypeSymbol controller)
    {
        var overridden = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        for (var type = controller; type is not null; type = type.BaseType)
        {
            foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (method.OverriddenMethod is not null) overridden.Add(method.OverriddenMethod);
                if (!overridden.Contains(method)) yield return method;
            }
        }
    }

    private static IEnumerable<IMethodSymbol> OverrideChain(IMethodSymbol method)
    {
        for (var current = method; current is not null; current = current.OverriddenMethod)
            yield return current;
    }

    private static bool IsRouteProvider(AttributeData attribute) =>
        attribute.AttributeClass!.AllInterfaces.Any(i =>
            i.ToDisplayString() == "Microsoft.AspNetCore.Mvc.Routing.IRouteTemplateProvider");

    private static IReadOnlyList<string> ControllerPrefixes(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            var routes = MvcAttributes(current).Where(a => a.AttributeClass!.Name == "RouteAttribute")
                .Select(Template).ToList();
            if (routes.Count > 0) return routes;
        }
        return [""];
    }

    private static bool IsController(INamedTypeSymbol type)
    {
        var candidate = type.Name.EndsWith("Controller", StringComparison.OrdinalIgnoreCase);
        for (var ancestor = type; ancestor is not null; ancestor = ancestor.BaseType)
        {
            foreach (var attribute in MvcAttributes(ancestor))
            {
                if (attribute.AttributeClass!.Name == "NonControllerAttribute") return false;
                if (attribute.AttributeClass.Name is "ControllerAttribute" or "ApiControllerAttribute") candidate = true;
            }
        }
        return candidate;
    }

    private static IEnumerable<(HttpVerb Verb, string Template)> HttpOperations(IEnumerable<AttributeData> attributes)
    {
        foreach (var attribute in attributes)
        {
            var name = attribute.AttributeClass!.Name;
            if (name == "AcceptVerbsAttribute")
            {
                var template = attribute.NamedArguments.FirstOrDefault(arg => arg.Key == "Route").Value.Value as string ?? "";
                foreach (var arg in attribute.ConstructorArguments)
                {
                    IEnumerable<TypedConstant> methods = arg.Kind == TypedConstantKind.Array ? arg.Values : [arg];
                    foreach (var method in methods)
                    {
                        if (method.Value is not string token || !Enum.TryParse<HttpVerb>(token, true, out var verb)
                            || !string.Equals(token, verb.ToString(), StringComparison.OrdinalIgnoreCase))
                            throw new NotSupportedException($"Неподдерживаемый HTTP-метод: {method.Value}");
                        yield return (verb, template);
                    }
                }
            }
            else if (name.StartsWith("Http") && name.EndsWith("Attribute")
                && Enum.TryParse<HttpVerb>(name[4..^9], true, out var verb))
            {
                yield return (verb, Template(attribute));
            }
        }
    }

    private static IEnumerable<AttributeData> MvcAttributes(ISymbol symbol) =>
        symbol.GetAttributes().Where(a => a.AttributeClass?.ContainingNamespace.ToDisplayString() == "Microsoft.AspNetCore.Mvc");

    private static string Template(AttributeData attribute) =>
        attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";

    private static string Combine(string prefix, string template)
    {
        if (template.StartsWith("~/")) return template[1..];
        if (template.StartsWith('/')) return template;
        return $"{prefix.TrimEnd('/')}/{template}";
    }

    private static Parameter? ParameterFor(IParameterSymbol parameter, string route, DtoSchemas schemas, string? description)
    {
        var type = parameter.Type;
        var attributes = MvcAttributes(parameter).ToList();
        if (type.ToDisplayString() == "System.Threading.CancellationToken" ||
            attributes.Any(a => a.AttributeClass!.Name == "FromServicesAttribute")) return null;

        var binding = attributes.FirstOrDefault(a => a.AttributeClass!.Name is
            "FromHeaderAttribute" or "FromRouteAttribute" or "FromQueryAttribute" or "FromBodyAttribute");
        var name = binding?.NamedArguments.FirstOrDefault(a => a.Key == "Name").Value.Value as string ?? parameter.Name;
        var typeName = Display(type);
        var source = binding?.AttributeClass?.Name switch
        {
            "FromHeaderAttribute" => ParameterSource.Header,
            "FromRouteAttribute" => ParameterSource.Route,
            "FromQueryAttribute" => ParameterSource.Query,
            "FromBodyAttribute" => ParameterSource.Body,
            _ when route.Contains("{" + name + "}", StringComparison.OrdinalIgnoreCase) => ParameterSource.Route,
            _ when type.TypeKind == TypeKind.Enum || Generation.TypeMapper.Map(typeName).Type != "object" => ParameterSource.Query,
            _ => ParameterSource.Body
        };
        var required = source == ParameterSource.Route || (!typeName.EndsWith('?') && !parameter.HasExplicitDefaultValue);
        return new Parameter(name, typeName, source, required, description) { Schema = schemas.Create(type) };
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    private static List<ApiResponse> Responses(IMethodSymbol method, IEnumerable<AttributeData> attributes, DtoSchemas schemas)
    {
        var result = new List<ApiResponse>();
        var type = method.ReturnType;
        while (type is INamedTypeSymbol { TypeArguments.Length: 1 } wrapper &&
            wrapper.Name is "Task" or "ValueTask" or "ActionResult")
            type = wrapper.TypeArguments[0];
        var inferred = type.SpecialType == SpecialType.System_Void || type.Name is "IActionResult" or "ActionResult" or "Task" or "ValueTask" ? null : type;
        foreach (var attribute in attributes)
        {
            var args = attribute.ConstructorArguments;
            if (args.FirstOrDefault(a => a.Value is int).Value is not int status) continue;
            var body = attribute.AttributeClass!.TypeArguments.FirstOrDefault() ??
                args.FirstOrDefault(a => a.Kind == TypedConstantKind.Type).Value as ITypeSymbol;
            if (status is >= 200 and < 300 and not 204) body ??= inferred;
            if (!result.Any(response => response.StatusCode == status))
                result.Add(Response(status, body, schemas));
        }
        if (result.Count == 0 && inferred is not null) result.Add(Response(200, inferred, schemas));
        return result;
    }

    private static ApiResponse Response(int status, ITypeSymbol? type, DtoSchemas schemas) =>
        type is null ? new ApiResponse(status) : new ApiResponse(status, Display(type)) { Schema = schemas.Create(type) };
}
