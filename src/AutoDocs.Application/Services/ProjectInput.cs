namespace AutoDocs.Application.Services;

public static class ProjectInput
{
    public static string Resolve(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Укажите путь к файлу проекта.");
        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(fullPath), ".csproj", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Необходимо указать файл .csproj.");
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Файл проекта не найден.", fullPath);
        return fullPath;
    }
}
