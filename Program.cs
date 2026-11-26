using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using ImageMagick;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly object OutputLock = new();

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 3 || !string.Equals(args[0], "--run", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Usage: TextureWorker --run <input-folder> <output-folder>");
            return 2;
        }

        try
        {
            var manifestLine = await Console.In.ReadLineAsync()
                ?? throw new InvalidDataException("The desktop app did not provide a file manifest.");
            var manifest = JsonSerializer.Deserialize<List<string>>(manifestLine, JsonOptions)
                ?? throw new InvalidDataException("The file manifest was empty or invalid.");
            await RunAsync(args[1], args[2], manifest);
            return 0;
        }
        catch (Exception exception)
        {
            Emit(new WorkerEvent("fatal", "error", exception.Message, Exception: exception.ToString()));
            return 1;
        }
    }

    private static async Task RunAsync(string inputPath, string outputPath, IReadOnlyCollection<string> manifest)
    {
        var inputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(inputPath));
        var outputRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputPath));

        if (!Directory.Exists(inputRoot))
        {
            throw new DirectoryNotFoundException($"Input folder does not exist: {inputRoot}");
        }

        if (PathsEqual(inputRoot, outputRoot))
        {
            throw new ArgumentException("The output folder must be different from the input folder.");
        }

        Directory.CreateDirectory(outputRoot);
        var files = manifest
            .Select(Path.GetFullPath)
            .Where(file => IsSupportedAsset(file) && IsSameOrChildPath(file, inputRoot))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var ytdFiles = files
            .Where(file => Path.GetExtension(file).Equals(".ytd", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var modelFiles = files.Except(ytdFiles, StringComparer.OrdinalIgnoreCase).ToList();
        var associatedYtdKeys = new HashSet<string>(
            ytdFiles.Select(file => GetAssociationKey(file, inputRoot)),
            StringComparer.OrdinalIgnoreCase);
        using var cancellation = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (await Console.In.ReadLineAsync() is { } line)
            {
                if (string.Equals(line.Trim(), "cancel", StringComparison.OrdinalIgnoreCase))
                {
                    cancellation.Cancel();
                    return;
                }
            }
        });

        var stopwatch = Stopwatch.StartNew();
        var progress = new RunProgress(files.Count);
        var ytdTransparency = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var options = new ParallelOptions
        {
            CancellationToken = cancellation.Token,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8)
        };

        try
        {
            await Parallel.ForEachAsync(ytdFiles, options, async (file, token) =>
            {
                token.ThrowIfCancellationRequested();
                var hasTransparency = await ProcessFileAsync(
                    file,
                    inputRoot,
                    outputRoot,
                    progress,
                    token,
                    associatedYtdHasTransparency: null);
                if (hasTransparency is bool value)
                {
                    ytdTransparency[GetAssociationKey(file, inputRoot)] = value;
                }
            });

            if (!cancellation.IsCancellationRequested)
            {
                await Parallel.ForEachAsync(modelFiles, options, async (file, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    var associationKey = GetAssociationKey(file, inputRoot);
                    bool? hasTransparency = ytdTransparency.TryGetValue(
                        associationKey,
                        out var knownTransparency)
                        ? knownTransparency
                        : null;
                    if (hasTransparency is null && associatedYtdKeys.Contains(associationKey))
                    {
                        hasTransparency = true;
                        Emit(new WorkerEvent(
                            "log",
                            "warning",
                            $"Could not determine transparency for the matching YTD; using DXT5 conservatively: {associationKey}",
                            File: Path.GetRelativePath(inputRoot, file)));
                    }

                    await ProcessFileAsync(
                        file,
                        inputRoot,
                        outputRoot,
                        progress,
                        token,
                        hasTransparency);
                });
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Emit(new WorkerEvent("log", "warning", "Cancellation requested; active file operations have finished."));
        }

        CleanupTemporaryFiles(outputRoot);
        stopwatch.Stop();
        Emit(new WorkerEvent(
            "completed",
            "info",
            cancellation.IsCancellationRequested ? "Processing cancelled." : "Processing complete.",
            TotalFiles: files.Count,
            ProcessedFiles: progress.Processed,
            ConvertedFiles: progress.ConvertedFiles,
            ConvertedTextures: progress.ConvertedTextures,
            SkippedTextures: progress.SkippedTextures,
            FailedFiles: progress.FailedFiles,
            ElapsedMilliseconds: stopwatch.ElapsedMilliseconds,
            Cancelled: cancellation.IsCancellationRequested,
            OutputFolder: outputRoot));
    }

    internal static string GetAssociationKey(string file, string inputRoot) =>
        Path.ChangeExtension(Path.GetRelativePath(inputRoot, file), null)!;

    private static bool IsSupportedAsset(string path) =>
        Path.GetExtension(path) is var extension &&
        (extension.Equals(".ydr", StringComparison.OrdinalIgnoreCase) ||
         extension.Equals(".ydd", StringComparison.OrdinalIgnoreCase) ||
         extension.Equals(".yft", StringComparison.OrdinalIgnoreCase) ||
         extension.Equals(".ytd", StringComparison.OrdinalIgnoreCase));

    private static void CleanupTemporaryFiles(string outputRoot)
    {
        var removedFiles = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(outputRoot, "*.tmp", SearchOption.AllDirectories))
            {
                var temporaryName = Path.GetFileNameWithoutExtension(path);
                var separator = temporaryName.LastIndexOf('.');
                if (separator <= 0 ||
                    !Guid.TryParseExact(temporaryName[(separator + 1)..], "N", out _) ||
                    !IsSupportedAsset(temporaryName[..separator]))
                {
                    continue;
                }

                try
                {
                    File.Delete(path);
                    removedFiles++;
                }
                catch (IOException exception)
                {
                    EmitTemporaryCleanupWarning(outputRoot, path, exception);
                }
                catch (UnauthorizedAccessException exception)
                {
                    EmitTemporaryCleanupWarning(outputRoot, path, exception);
                }
            }
        }
        catch (IOException exception)
        {
            Emit(new WorkerEvent(
                "log",
                "warning",
                $"Could not scan the output folder for leftover temporary files: {exception.Message}"));
        }
        catch (UnauthorizedAccessException exception)
        {
            Emit(new WorkerEvent(
                "log",
                "warning",
                $"Could not scan the output folder for leftover temporary files: {exception.Message}"));
        }

        if (removedFiles > 0)
        {
            Emit(new WorkerEvent(
                "log",
                "info",
                $"Removed {removedFiles} leftover temporary file(s)."));
        }
    }

    private static void EmitTemporaryCleanupWarning(string outputRoot, string path, Exception exception) =>
        Emit(new WorkerEvent(
            "log",
            "warning",
            $"Could not remove leftover temporary file '{Path.GetRelativePath(outputRoot, path)}': {exception.Message}"));

    private static async ValueTask<bool?> ProcessFileAsync(
        string inputFile,
        string inputRoot,
        string outputRoot,
        RunProgress progress,
        CancellationToken cancellationToken,
        bool? associatedYtdHasTransparency)
    {
        var relativePath = Path.GetRelativePath(inputRoot, inputFile);
        var outputFile = Path.Combine(outputRoot, relativePath);
        var stage = "Reading asset";
        string? currentTextureName = null;
        string? currentPixelFormat = null;
        int? currentTextureWidth = null;
        int? currentTextureHeight = null;
        int? currentMipmapCount = null;

        Emit(new WorkerEvent("fileStarted", "info", $"Reading: {relativePath}", File: relativePath));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceBytes = await File.ReadAllBytesAsync(inputFile, cancellationToken);
            stage = "Loading Rockstar resource";
            var asset = LoadAsset(inputFile, sourceBytes);
            var textureDictionaries = GetTextureDictionaries(asset);
            var embeddedTextures = asset is YdrFile or YddFile or YftFile;
            var isYtd = asset is YtdFile;
            var ytdHasTransparency = false;

            var changed = false;
            var convertedInFile = 0;
            var skippedInFile = 0;
            foreach (var dictionary in textureDictionaries)
            {
                foreach (var texture in GetTextures(dictionary))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage = "Analyzing textures";
                    var textureName = string.IsNullOrWhiteSpace(texture.Name)
                        ? $"0x{texture.NameHash:X8}"
                        : texture.Name;
                    currentTextureName = textureName;
                    currentPixelFormat = texture.Format.ToString();
                    currentTextureWidth = texture.Width;
                    currentTextureHeight = texture.Height;
                    currentMipmapCount = texture.Levels;
                    bool? textureHasTransparency = null;
                    if (isYtd)
                    {
                        stage = "Analyzing texture transparency";
                        textureHasTransparency = TextureOptimization.HasTransparency(texture);
                        ytdHasTransparency |= textureHasTransparency.Value;
                        Emit(new WorkerEvent(
                            "log",
                            "info",
                            textureHasTransparency.Value
                                ? $"Transparent pixels detected in YTD texture: {textureName}"
                                : $"YTD texture is opaque: {textureName}",
                            File: relativePath,
                            Texture: textureName));
                    }

                    var action = TextureOptimization.Analyze(
                        texture,
                        embeddedTextures,
                        isYtd ? textureHasTransparency : associatedYtdHasTransparency);
                    Emit(new WorkerEvent(
                        "texture",
                        "info",
                        $"Texture: {textureName} | {texture.Width}x{texture.Height} | {texture.Format} | {texture.Levels} mip levels",
                        File: relativePath,
                        Texture: textureName,
                        PixelFormat: texture.Format.ToString(),
                        Width: texture.Width,
                        Height: texture.Height,
                        MipmapCount: texture.Levels));

                    if (!action.RequiresChanges)
                    {
                        skippedInFile++;
                        currentTextureName = null;
                        currentPixelFormat = null;
                        currentTextureWidth = null;
                        currentTextureHeight = null;
                        currentMipmapCount = null;
                        continue;
                    }

                    stage = "Converting texture";
                    if (action.ConvertToDxt5)
                    {
                        Emit(new WorkerEvent(
                            "log",
                            "info",
                            $"Converting {texture.Format} to DXT5: {textureName}",
                            File: relativePath,
                            Texture: textureName));
                    }
                    else if (action.ConvertToDxt1)
                    {
                        Emit(new WorkerEvent(
                            "log",
                            "info",
                            $"Converting {texture.Format} to DXT1: {textureName}",
                            File: relativePath,
                            Texture: textureName));
                    }

                    if (action.TargetWidth != action.OriginalWidth ||
                        action.TargetHeight != action.OriginalHeight)
                    {
                        Emit(new WorkerEvent(
                            "log",
                            "info",
                            $"Resizing {textureName} from {action.OriginalWidth}x{action.OriginalHeight} to {action.TargetWidth}x{action.TargetHeight}.",
                            File: relativePath,
                            Texture: textureName));
                    }

                    if (action.ReduceMipmaps)
                    {
                        Emit(new WorkerEvent(
                            "log",
                            "info",
                            $"Reducing mip levels for {textureName} from {action.OriginalLevels} to 10.",
                            File: relativePath,
                            Texture: textureName));
                    }

                    TextureOptimization.Apply(texture, action);
                    changed = true;
                    convertedInFile++;
                    currentTextureName = null;
                    currentPixelFormat = null;
                    currentTextureWidth = null;
                    currentTextureHeight = null;
                    currentMipmapCount = null;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            stage = "Writing output";
            Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
            if (changed)
            {
                Emit(new WorkerEvent("log", "info", $"Rebuilding asset: {relativePath}", File: relativePath));
                var rebuiltBytes = SaveAsset(asset);
                await WriteAtomicallyAsync(outputFile, rebuiltBytes, cancellationToken);
            }
            else
            {
                await CopyAtomicallyAsync(inputFile, outputFile, cancellationToken);
            }

            progress.RecordSuccess(convertedInFile, skippedInFile);
            Emit(new WorkerEvent(
                "fileCompleted",
                "info",
                changed ? $"Saved optimized asset: {relativePath}" : $"Saved unchanged asset: {relativePath}",
                File: relativePath,
                ConvertedTextures: convertedInFile,
                SkippedTextures: skippedInFile,
                ConvertedFiles: changed ? 1 : 0));
            return isYtd ? ytdHasTransparency : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var failurePath = Path.Combine(outputRoot, "Failed", relativePath);
            var failureLog = Path.ChangeExtension(failurePath, ".log");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(failurePath)!);
                await CopyAtomicallyAsync(inputFile, failurePath, CancellationToken.None);
                var textureContext = currentTextureName is null
                    ? string.Empty
                    : $"{Environment.NewLine}Texture: {currentTextureName}{Environment.NewLine}" +
                      $"Pixel Format: {currentPixelFormat}{Environment.NewLine}" +
                      $"Resolution: {currentTextureWidth}x{currentTextureHeight}{Environment.NewLine}" +
                      $"Mip levels: {currentMipmapCount}{Environment.NewLine}";
                await File.WriteAllTextAsync(
                    failureLog,
                    $"File: {relativePath}{Environment.NewLine}Stage: {stage}{textureContext}{Environment.NewLine}{exception}",
                    CancellationToken.None);
            }
            catch (Exception failureWriteException)
            {
                Emit(new WorkerEvent(
                    "log",
                    "error",
                    $"Could not preserve failed asset '{relativePath}': {failureWriteException}",
                    File: relativePath));
            }

            var completed = progress.RecordFailure();
            Emit(new WorkerEvent(
                "fileFailed",
                "error",
                $"Failed during {stage}: {relativePath} - {exception.Message}",
                File: relativePath,
                Stage: stage,
                Texture: currentTextureName,
                PixelFormat: currentPixelFormat,
                Width: currentTextureWidth,
                Height: currentTextureHeight,
                MipmapCount: currentMipmapCount,
                Exception: exception.ToString(),
                FailedFiles: 1,
                ProcessedFiles: completed));
            return null;
        }
    }

    private static object LoadAsset(string path, byte[] bytes)
    {
        // Per-type resource versions match CodeWalker's own Load() overrides.
        object asset = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ydr" => Load(new YdrFile(), bytes, 165u),
            ".ydd" => Load(new YddFile(), bytes, 165u),
            ".yft" => Load(new YftFile(), bytes, 162u),
            ".ytd" => Load(new YtdFile(), bytes, 13u),
            _ => throw new NotSupportedException($"Unsupported asset format: {Path.GetExtension(path)}")
        };

        return asset;
    }

    private static T Load<T>(T file, byte[] bytes, uint version) where T : class, PackedFile
    {
        RpfFile.LoadResourceFile(file, bytes, version);
        return file;
    }

    private static byte[] SaveAsset(object asset) => asset switch
    {
        YdrFile ydr => ydr.Save(),
        YddFile ydd => ydd.Save(),
        YftFile yft => yft.Save(),
        YtdFile ytd => ytd.Save(),
        _ => throw new InvalidOperationException("Unsupported asset type.")
    };

    private static IEnumerable<TextureDictionary> GetTextureDictionaries(object asset)
    {
        var dictionaries = new HashSet<TextureDictionary>(ReferenceEqualityComparer.Instance);

        void AddDrawable(DrawableBase? drawable)
        {
            var dictionary = drawable?.ShaderGroup?.TextureDictionary;
            if (dictionary is not null)
            {
                dictionaries.Add(dictionary);
            }
        }

        switch (asset)
        {
            case YtdFile ytd when ytd.TextureDict is not null:
                dictionaries.Add(ytd.TextureDict);
                break;
            case YdrFile ydr:
                AddDrawable(ydr.Drawable);
                break;
            case YddFile ydd:
                foreach (var drawable in ydd.Drawables ?? Array.Empty<Drawable>())
                {
                    AddDrawable(drawable);
                }
                break;
            case YftFile yft when yft.Fragment is { } fragment:
                AddDrawable(fragment.Drawable);
                foreach (var drawable in fragment.DrawableArray?.data_items ?? Array.Empty<FragDrawable>())
                {
                    AddDrawable(drawable);
                }
                AddDrawable(fragment.DrawableCloth);
                foreach (var cloth in fragment.Cloths?.data_items ?? Array.Empty<EnvironmentCloth>())
                {
                    AddDrawable(cloth.Drawable);
                }

                if (fragment.PhysicsLODGroup is { } physics)
                {
                    AddPhysicsDrawableTextures(physics.PhysicsLOD1);
                    AddPhysicsDrawableTextures(physics.PhysicsLOD2);
                    AddPhysicsDrawableTextures(physics.PhysicsLOD3);
                }
                break;
        }

        return dictionaries;

        void AddPhysicsDrawableTextures(FragPhysicsLOD? lod)
        {
            foreach (var child in lod?.Children?.data_items ?? Array.Empty<FragPhysTypeChild>())
            {
                AddDrawable(child.Drawable1);
                AddDrawable(child.Drawable2);
            }
        }
    }

    private static IEnumerable<Texture> GetTextures(TextureDictionary dictionary) =>
        dictionary.Textures?.data_items ?? Array.Empty<Texture>();

    private static async Task CopyAtomicallyAsync(string source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var sourceStream = new FileStream(
                source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destinationStream = new FileStream(
                temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await sourceStream.CopyToAsync(destinationStream, cancellationToken);
            }

            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static async Task WriteAtomicallyAsync(string destination, byte[] bytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrChildPath(string path, string parent)
    {
        var fullPath = Path.GetFullPath(path);
        var parentPrefix = parent.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.OrdinalIgnoreCase) ||
                           parent.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.OrdinalIgnoreCase)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return PathsEqual(fullPath, parent) ||
               fullPath.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase) ||
               (Path.DirectorySeparatorChar != Path.AltDirectorySeparatorChar &&
                fullPath.StartsWith(parent + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static void Emit(WorkerEvent value)
    {
        lock (OutputLock)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
            Console.Out.Flush();
        }
    }

    private sealed class RunProgress(int totalFiles)
    {
        private readonly object _sync = new();
        private int _processedFiles;
        private int _convertedFiles;
        private int _convertedTextures;
        private int _skippedTextures;
        private int _failedFiles;

        public int Processed => Read(() => _processedFiles);
        public int ConvertedFiles => Read(() => _convertedFiles);
        public int ConvertedTextures => Read(() => _convertedTextures);
        public int SkippedTextures => Read(() => _skippedTextures);
        public int FailedFiles => Read(() => _failedFiles);

        public void RecordSuccess(int convertedTextures, int skippedTextures)
        {
            lock (_sync)
            {
                if (convertedTextures > 0)
                {
                    _convertedFiles++;
                }

                _convertedTextures += convertedTextures;
                _skippedTextures += skippedTextures;
                EmitProgress(++_processedFiles);
            }
        }

        public int RecordFailure()
        {
            lock (_sync)
            {
                _failedFiles++;
                var processed = ++_processedFiles;
                EmitProgress(processed);
                return processed;
            }
        }

        private void EmitProgress(int processed)
        {
            Emit(new WorkerEvent(
                "progress",
                "info",
                $"Processed {processed} of {totalFiles} files.",
                ProcessedFiles: processed,
                TotalFiles: totalFiles,
                ConvertedFiles: ConvertedFiles,
                ConvertedTextures: ConvertedTextures,
                SkippedTextures: SkippedTextures,
                FailedFiles: FailedFiles));
        }

        private int Read(Func<int> value)
        {
            lock (_sync)
            {
                return value();
            }
        }
    }

    private sealed record WorkerEvent(
        string Type,
        string Level,
        string Message,
        string? File = null,
        string? Texture = null,
        string? PixelFormat = null,
        int? Width = null,
        int? Height = null,
        int? MipmapCount = null,
        int? TotalFiles = null,
        int? ProcessedFiles = null,
        int? ConvertedFiles = null,
        int? ConvertedTextures = null,
        int? SkippedTextures = null,
        int? FailedFiles = null,
        long? ElapsedMilliseconds = null,
        bool? Cancelled = null,
        string? OutputFolder = null,
        string? Stage = null,
        string? Exception = null);
}

internal static class TextureOptimization
{
    private const int MaxMipLevels = 10;

    public static TextureAction Analyze(
        Texture texture,
        bool embedded = false,
        bool? hasTransparency = null)
    {
        var width = (int)texture.Width;
        var height = (int)texture.Height;
        var targetWidth = width;
        var targetHeight = height;

        if (embedded && width == height)
        {
            var targetSide = IsPowerOfTwo(width) ? width : NearestPowerOfTwo(width);
            targetWidth = targetHeight = Math.Min(targetSide, 512);
        }
        else if (embedded && width == height * 2 && width > 512)
        {
            targetWidth = 512;
            targetHeight = 256;
        }
        else if (embedded && height == width * 2 && height > 512)
        {
            targetWidth = 256;
            targetHeight = 512;
        }
        else if (!embedded && width == 4096 && height == 2048)
        {
            targetWidth = 2048;
            targetHeight = 1024;
        }
        else if (!embedded && width == 2048 && height == 4096)
        {
            targetWidth = 1024;
            targetHeight = 2048;
        }
        else if (!embedded && width == height && !IsPowerOfTwo(width))
        {
            targetWidth = targetHeight = NearestPowerOfTwo(width);
        }

        var reduceMipmaps = texture.Levels > MaxMipLevels;
        var dimensionsChange = targetWidth != width || targetHeight != height;
        var formatNotAllowedForEmbedded =
            embedded &&
            texture.Format is not TextureFormat.D3DFMT_DXT1 and
                not TextureFormat.D3DFMT_DXT3 and
                not TextureFormat.D3DFMT_DXT5;
        var requiresDefaultDxt5 =
            texture.Format == TextureFormat.D3DFMT_A8R8G8B8 ||
            formatNotAllowedForEmbedded ||
            ((reduceMipmaps || dimensionsChange) &&
             texture.Format is not TextureFormat.D3DFMT_DXT1 and not TextureFormat.D3DFMT_DXT5);
        var targetFormat = hasTransparency.HasValue
            ? hasTransparency.Value || texture.Format == TextureFormat.D3DFMT_DXT5
                ? TextureFormat.D3DFMT_DXT5
                : TextureFormat.D3DFMT_DXT1
            : requiresDefaultDxt5
                ? TextureFormat.D3DFMT_DXT5
                : texture.Format;
        var convertToDxt5 =
            targetFormat == TextureFormat.D3DFMT_DXT5 &&
            texture.Format != TextureFormat.D3DFMT_DXT5;
        var convertToDxt1 =
            targetFormat == TextureFormat.D3DFMT_DXT1 &&
            texture.Format != TextureFormat.D3DFMT_DXT1;

        return new TextureAction(
            convertToDxt5,
            convertToDxt1,
            targetFormat,
            reduceMipmaps,
            width,
            height,
            targetWidth,
            targetHeight,
            texture.Levels);
    }

    public static bool HasTransparency(Texture texture)
    {
        if (texture.Format == TextureFormat.D3DFMT_ATI1)
        {
            return false;
        }

        var ddsInput = CreateDdsInput(texture);
        var dds = DDSIO.GetDDSFile(ddsInput);
        using var image = new MagickImage(dds);
        var alpha = image.Statistics(Channels.Alpha).GetChannel(PixelChannel.Alpha);
        return alpha is not null && alpha.Minimum < Quantum.Max;
    }

    public static void Apply(Texture texture, TextureAction action)
    {
        using var image = CreateMagickImage(texture);
        if (image.Width != (uint)action.TargetWidth || image.Height != (uint)action.TargetHeight)
        {
            image.Resize((uint)action.TargetWidth, (uint)action.TargetHeight);
        }

        var targetFormat = action.TargetFormat;
        var compression = targetFormat switch
        {
            TextureFormat.D3DFMT_DXT1 => "dxt1",
            TextureFormat.D3DFMT_DXT5 => "dxt5",
            _ => throw new NotSupportedException(
                $"Magick.NET DDS encoding does not support preserving {texture.Format} while changing this texture.")
        };

        image.Settings.SetDefine(MagickFormat.Dds, "compression", compression);
        image.Settings.SetDefine(
            MagickFormat.Dds,
            "mipmaps",
            TargetLevelsFor(action).ToString());

        var optimizedDds = image.ToByteArray(MagickFormat.Dds);
        var optimizedTexture = DDSIO.GetTexture(optimizedDds)
            ?? throw new InvalidDataException("DDS encoder returned no texture.");
        if (optimizedTexture.Width != action.TargetWidth || optimizedTexture.Height != action.TargetHeight)
        {
            throw new InvalidDataException("DDS encoder returned unexpected texture dimensions.");
        }

        if (optimizedTexture.Format != targetFormat)
        {
            throw new InvalidDataException(
                $"DDS encoder returned {optimizedTexture.Format}; expected {targetFormat}.");
        }

        var targetLevels = action.ReduceMipmaps ? MaxMipLevels : (int)action.OriginalLevels;
        if (optimizedTexture.Levels != targetLevels)
        {
            throw new InvalidDataException(
                $"DDS encoder returned {optimizedTexture.Levels} mip levels; expected {targetLevels}.");
        }

        texture.Width = optimizedTexture.Width;
        texture.Height = optimizedTexture.Height;
        texture.Depth = 1;
        texture.Stride = optimizedTexture.Stride;
        texture.Format = optimizedTexture.Format;
        texture.Levels = (byte)targetLevels;
        texture.Data = optimizedTexture.Data;
    }

    private static MagickImage CreateMagickImage(Texture texture)
    {
        if (texture.Format != TextureFormat.D3DFMT_ATI1)
        {
            return new MagickImage(DDSIO.GetDDSFile(CreateDdsInput(texture)));
        }

        var rgb = DecodeAti1Rgb(texture);
        var image = new MagickImage(MagickColors.Black, texture.Width, texture.Height);
        try
        {
            image.ImportPixels(
                rgb,
                new PixelImportSettings(texture.Width, texture.Height, StorageType.Char, "RGB"));
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static byte[] DecodeAti1Rgb(Texture texture)
    {
        var width = (int)texture.Width;
        var height = (int)texture.Height;
        if (width <= 0 || height <= 0)
        {
            throw new InvalidDataException($"ATI1 texture has invalid dimensions: {width}x{height}.");
        }

        var blockColumns = (width + 3) / 4;
        var blockRows = (height + 3) / 4;
        var baseLevelLength = checked(blockColumns * blockRows * 8);
        var source = texture.Data?.FullData
            ?? throw new InvalidDataException("ATI1 texture has no pixel data.");
        if (source.Length < baseLevelLength)
        {
            throw new InvalidDataException(
                $"ATI1 texture data is truncated: expected at least {baseLevelLength} bytes, found {source.Length}.");
        }

        var rgb = new byte[checked(width * height * 3)];
        Span<byte> palette = stackalloc byte[8];
        for (var blockY = 0; blockY < blockRows; blockY++)
        {
            for (var blockX = 0; blockX < blockColumns; blockX++)
            {
                var blockOffset = checked((blockY * blockColumns + blockX) * 8);
                var endpoint0 = source[blockOffset];
                var endpoint1 = source[blockOffset + 1];
                palette[0] = endpoint0;
                palette[1] = endpoint1;

                if (endpoint0 > endpoint1)
                {
                    for (var index = 1; index <= 6; index++)
                    {
                        palette[index + 1] = (byte)(((7 - index) * endpoint0 + index * endpoint1) / 7);
                    }
                }
                else
                {
                    for (var index = 1; index <= 4; index++)
                    {
                        palette[index + 1] = (byte)(((5 - index) * endpoint0 + index * endpoint1) / 5);
                    }

                    palette[6] = 0;
                    palette[7] = byte.MaxValue;
                }

                ulong indices = 0;
                for (var index = 0; index < 6; index++)
                {
                    indices |= (ulong)source[blockOffset + 2 + index] << (index * 8);
                }

                for (var pixelY = 0; pixelY < 4; pixelY++)
                {
                    var y = blockY * 4 + pixelY;
                    if (y >= height)
                    {
                        break;
                    }

                    for (var pixelX = 0; pixelX < 4; pixelX++)
                    {
                        var x = blockX * 4 + pixelX;
                        if (x >= width)
                        {
                            break;
                        }

                        var pixelIndex = pixelY * 4 + pixelX;
                        var value = palette[(int)((indices >> (pixelIndex * 3)) & 0x07)];
                        var destination = (y * width + x) * 3;
                        rgb[destination] = value;
                        rgb[destination + 1] = value;
                        rgb[destination + 2] = value;
                    }
                }
            }
        }

        return rgb;
    }

    private static Texture CreateDdsInput(Texture texture) => new()
    {
        Width = texture.Width,
        Height = texture.Height,
        Depth = texture.Depth,
        Format = texture.Format,
        Levels = GetDdsInputMipLevels(texture),
        Data = texture.Data
    };

    private static byte GetDdsInputMipLevels(Texture texture)
    {
        if (texture.Width == 0 || texture.Height == 0 || texture.Levels == 0)
        {
            throw new InvalidDataException(
                $"Texture has invalid dimensions or mip count: {texture.Width}x{texture.Height}, {texture.Levels} mip levels.");
        }

        var minimumDimension = Math.Min(texture.Width, texture.Height);
        var maximumDdsInputLevels = 1;
        while (minimumDimension > 1)
        {
            minimumDimension /= 2;
            maximumDdsInputLevels++;
        }

        return (byte)Math.Min(texture.Levels, maximumDdsInputLevels);
    }

    private static bool IsPowerOfTwo(int value) => value > 0 && (value & (value - 1)) == 0;

    private static int TargetLevelsFor(TextureAction action)
    {
        var targetLevels = action.ReduceMipmaps ? MaxMipLevels : action.OriginalLevels;

        // A texture cannot hold more mip levels than its dimensions allow
        // (levels = floor(log2(maxDim)) + 1). The DDS encoder stops at 1x1,
        // so clamp the requested count for small or non-square targets.
        var maxLevels = LargestPowerOfTwoNotExceeding(Math.Max(action.TargetWidth, action.TargetHeight));
        var dimensionLevels = (int)Math.Log2(maxLevels) + 1;
        return Math.Max(0, Math.Min(targetLevels - 1, dimensionLevels - 1));
    }

    private static int LargestPowerOfTwoNotExceeding(int value)
    {
        var result = 1;
        while (result < value && result < 16384)
        {
            result <<= 1;
        }

        return result;
    }

    private static int NearestPowerOfTwo(int value)
    {
        var lower = 1;
        while (lower < 32768 && lower <= value / 2)
        {
            lower *= 2;
        }

        var upper = Math.Min(32768, lower * 2);
        return value - lower < upper - value ? lower : upper;
    }

    internal readonly record struct TextureAction(
        bool ConvertToDxt5,
        bool ConvertToDxt1,
        TextureFormat TargetFormat,
        bool ReduceMipmaps,
        int OriginalWidth,
        int OriginalHeight,
        int TargetWidth,
        int TargetHeight,
        byte OriginalLevels)
    {
        public bool RequiresChanges =>
            ConvertToDxt5 ||
            ConvertToDxt1 ||
            ReduceMipmaps ||
            TargetWidth != OriginalWidth ||
            TargetHeight != OriginalHeight;
    }
}
