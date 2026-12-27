using System.Text.Json;

namespace Lumio.Imaging;

public sealed class TemplateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _templatesDirectory;

    public TemplateStore(string? customDirectory = null)
    {
        _templatesDirectory = customDirectory
            ?? Lumio.Core.Storage.LumioDataFolder.Resolve(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lumio",
                "Templates");
        
        EnsureDefaultTemplates();
    }

    public string TemplatesDirectory => _templatesDirectory;

    /// <summary>Folder for PNG frames, backgrounds and graphic elements loaded from the admin menu.</summary>
    public string AssetsDirectory => Path.Combine(_templatesDirectory, "Assets");

    public void EnsureDefaultTemplates()
    {
        Directory.CreateDirectory(_templatesDirectory);

        var defaults = new[]
        {
            BuiltInTemplates.CreateSinglePhotoPostcard(),
            BuiltInTemplates.CreateQuadCollage(),
            BuiltInTemplates.CreateDoubleStripForSelphy(),
        };

        foreach (var t in defaults)
        {
            var file = Path.Combine(_templatesDirectory, $"{t.Id}.json");
            if (!File.Exists(file))
            {
                Save(t);
            }
            else if (t.Id == "double-strip-10x15")
            {
                // Older installs had a 3-photo landscape strip: upgrade to the 4-photo 5x15 double strip once.
                try
                {
                    var existing = JsonSerializer.Deserialize<BoothTemplate>(File.ReadAllText(file), JsonOptions);
                    if (existing is null || existing.RequiredPhotosCount != 4 || existing.Width != t.Width || existing.Height != t.Height || existing.CutLineX is null)
                        Save(t);
                }
                catch
                {
                    Save(t);
                }
            }
        }
    }

    /// <summary>
    /// Copies a PNG chosen by the admin into Lumio's assets folder and returns the stored path.
    /// Works for frames (overlays), backgrounds and other graphic elements without editing JSON by hand.
    /// </summary>
    public string ImportPng(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("PNG file not found.", sourcePath);
        if (!string.Equals(Path.GetExtension(sourcePath), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only PNG files are supported.");

        Directory.CreateDirectory(AssetsDirectory);
        var safeName = new string(Path.GetFileNameWithoutExtension(sourcePath)
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        if (safeName.Length == 0)
            safeName = "graphic";
        var target = Path.Combine(AssetsDirectory, $"{safeName}-{Guid.NewGuid():N}.png");
        File.Copy(sourcePath, target);
        return target;
    }

    /// <summary>Sets (or clears with null/empty) the PNG background of an existing template.</summary>
    public BoothTemplate? SetBackgroundPng(string templateId, string? pngPath)
    {
        var template = GetById(templateId);
        if (template is null) return null;
        template.BackgroundImagePath = string.IsNullOrWhiteSpace(pngPath) ? null : pngPath;
        Save(template);
        return template;
    }

    /// <summary>Sets (or clears with null/empty) the PNG frame/graphic overlay of an existing template.</summary>
    public BoothTemplate? SetOverlayPng(string templateId, string? pngPath)
    {
        var template = GetById(templateId);
        if (template is null) return null;
        template.OverlayImagePath = string.IsNullOrWhiteSpace(pngPath) ? null : pngPath;
        Save(template);
        return template;
    }

    public IReadOnlyList<BoothTemplate> GetAllTemplates()
    {
        Directory.CreateDirectory(_templatesDirectory);
        var list = new List<BoothTemplate>();

        foreach (var file in Directory.EnumerateFiles(_templatesDirectory, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var template = JsonSerializer.Deserialize<BoothTemplate>(json, JsonOptions);
                if (template is not null)
                {
                    // Built-in layouts were saved with the name in the language of the first start
                    if (BuiltInTemplates.LocalizedName(template.Id) is { } builtInName)
                        template.Name = builtInName;
                    list.Add(template);
                }
            }
            catch
            {
                // Skip invalid template file
            }
        }

        if (list.Count == 0)
        {
            list.Add(BuiltInTemplates.CreateSinglePhotoPostcard());
        }

        return list;
    }

    public BoothTemplate? GetById(string id)
    {
        return GetAllTemplates().FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? GetAllTemplates().FirstOrDefault();
    }

    public void Save(BoothTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        Directory.CreateDirectory(_templatesDirectory);

        var file = Path.Combine(_templatesDirectory, $"{template.Id}.json");
        var json = JsonSerializer.Serialize(template, JsonOptions);
        File.WriteAllText(file, json);
    }

    public void Delete(string id)
    {
        var file = Path.Combine(_templatesDirectory, $"{id}.json");
        if (File.Exists(file))
            File.Delete(file);
    }
}
