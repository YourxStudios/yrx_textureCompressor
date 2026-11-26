using CodeWalker.GameFiles;
using CodeWalker.Utils;
using ImageMagick;
using System.Diagnostics;
using System.Text.Json;
using Xunit;

public sealed class TextureOptimizationTests
{
    [Theory]
    [InlineData(1000, 1000, 1024)]
    [InlineData(900, 900, 1024)]
    [InlineData(700, 700, 512)]
    [InlineData(500, 500, 512)]
    public void SquareNonPowerOfTwoUsesNearestPowerOfTwo(int width, int height, int expected)
    {
        var action = TextureOptimization.Analyze(CreateTexture(width, height));

        Assert.Equal(expected, action.TargetWidth);
        Assert.Equal(expected, action.TargetHeight);
        Assert.True(action.RequiresChanges);
    }

    [Fact]
    public void ExistingPowerOfTwoResolutionIsNotResized()
    {
        var action = TextureOptimization.Analyze(CreateTexture(1024, 1024));

        Assert.False(action.RequiresChanges);
        Assert.Equal(1024, action.TargetWidth);
        Assert.Equal(1024, action.TargetHeight);
    }

    [Theory]
    [InlineData(4096, 2048, 2048, 1024)]
    [InlineData(2048, 4096, 1024, 2048)]
    public void OnlySpecifiedLargeResolutionsAreReduced(
        int width,
        int height,
        int expectedWidth,
        int expectedHeight)
    {
        var action = TextureOptimization.Analyze(CreateTexture(width, height));

        Assert.Equal(expectedWidth, action.TargetWidth);
        Assert.Equal(expectedHeight, action.TargetHeight);
        Assert.True(action.RequiresChanges);
    }

    [Theory]
    [InlineData(2048, 1024, 512, 256)]
    [InlineData(1024, 2048, 256, 512)]
    [InlineData(1500, 750, 512, 256)]
    public void EmbeddedTwoToOneTexturesRespectResolutionCaps(
        int width,
        int height,
        int expectedWidth,
        int expectedHeight)
    {
        var action = TextureOptimization.Analyze(CreateTexture(width, height), embedded: true);

        Assert.Equal(expectedWidth, action.TargetWidth);
        Assert.Equal(expectedHeight, action.TargetHeight);
        Assert.True(action.RequiresChanges);
    }

    [Theory]
    [InlineData(1024, 1024)]
    [InlineData(900, 900)]
    public void EmbeddedSquareTexturesAreLimitedTo512(int width, int height)
    {
        var action = TextureOptimization.Analyze(CreateTexture(width, height), embedded: true);

        Assert.Equal(512, action.TargetWidth);
        Assert.Equal(512, action.TargetHeight);
        Assert.True(action.RequiresChanges);
    }

    [Theory]
    [InlineData(512, 256)]
    [InlineData(256, 512)]
    [InlineData(512, 512)]
    public void EmbeddedTexturesAtTheirResolutionCapsStayUnchanged(int width, int height)
    {
        var action = TextureOptimization.Analyze(CreateTexture(width, height), embedded: true);

        Assert.False(action.RequiresChanges);
        Assert.Equal(width, action.TargetWidth);
        Assert.Equal(height, action.TargetHeight);
    }

    [Theory]
    [InlineData(TextureFormat.D3DFMT_DXT1)]
    [InlineData(TextureFormat.D3DFMT_DXT3)]
    [InlineData(TextureFormat.D3DFMT_DXT5)]
    public void EmbeddedSupportedDxtFormatsAreAllowed(TextureFormat format)
    {
        var texture = CreateTexture(128, 128);
        texture.Format = format;

        var action = TextureOptimization.Analyze(texture, embedded: true);

        Assert.False(action.ConvertToDxt5);
        Assert.False(action.RequiresChanges);
    }

    [Fact]
    public void EmbeddedNonDxtFormatIsForcedToDxt5()
    {
        var texture = CreateTexture(4, 4);
        texture.Format = TextureFormat.D3DFMT_ATI2;
        texture.Stride = 16;
        texture.Data = new TextureData { FullData = new byte[16] };
        var action = TextureOptimization.Analyze(texture, embedded: true);

        Assert.True(action.ConvertToDxt5);
        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
    }

    [Fact]
    public void Ati1BlocksDecodeToGrayscaleRgb()
    {
        var texture = CreateTexture(4, 4);
        texture.Format = TextureFormat.D3DFMT_ATI1;
        texture.Stride = 8;
        ulong indices = (1UL << 3) | (2UL << 6) | (7UL << 9);
        var block = new byte[8];
        block[0] = 255;
        for (var index = 0; index < 6; index++)
        {
            block[index + 2] = (byte)(indices >> (index * 8));
        }

        texture.Data = new TextureData { FullData = block };

        var rgb = TextureOptimization.DecodeAti1Rgb(texture);

        Assert.Equal(
            new byte[] { 255, 255, 255, 0, 0, 0, 218, 218, 218, 36, 36, 36 },
            rgb.Take(12));
    }

    [Fact]
    public void Ati1TextureCanBeRecompressedAsDxt5()
    {
        var texture = CreateTexture(4, 4);
        texture.Format = TextureFormat.D3DFMT_ATI1;
        texture.Stride = 8;
        texture.Data = new TextureData { FullData = new byte[] { 255, 0, 0, 0, 0, 0, 0, 0 } };
        var action = TextureOptimization.Analyze(texture, embedded: true);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
        Assert.NotEmpty(texture.Data.FullData);
    }

    [Fact]
    public void NewEmbeddedLimitsDoNotApplyToStandaloneYtdTextures()
    {
        var texture = CreateTexture(2048, 1024);
        texture.Format = TextureFormat.D3DFMT_ATI2;

        var action = TextureOptimization.Analyze(texture);

        Assert.False(action.RequiresChanges);
        Assert.False(action.ConvertToDxt5);
        Assert.Equal(2048, action.TargetWidth);
        Assert.Equal(1024, action.TargetHeight);
    }

    [Fact]
    public void A8R8G8B8IsMarkedForDxt5Conversion()
    {
        var texture = CreateTexture(128, 128);
        texture.Format = TextureFormat.D3DFMT_A8R8G8B8;

        var action = TextureOptimization.Analyze(texture);

        Assert.True(action.ConvertToDxt5);
        Assert.True(action.RequiresChanges);
    }

    [Theory]
    [InlineData(false, TextureFormat.D3DFMT_DXT1, TextureFormat.D3DFMT_DXT1)]
    [InlineData(false, TextureFormat.D3DFMT_DXT3, TextureFormat.D3DFMT_DXT1)]
    [InlineData(false, TextureFormat.D3DFMT_DXT5, TextureFormat.D3DFMT_DXT5)]
    [InlineData(true, TextureFormat.D3DFMT_DXT1, TextureFormat.D3DFMT_DXT5)]
    [InlineData(true, TextureFormat.D3DFMT_DXT3, TextureFormat.D3DFMT_DXT5)]
    [InlineData(true, TextureFormat.D3DFMT_DXT5, TextureFormat.D3DFMT_DXT5)]
    public void TransparencySelectsDxtFormatAndPreservesExistingDxt5(
        bool hasTransparency,
        TextureFormat sourceFormat,
        TextureFormat targetFormat)
    {
        var texture = CreateTexture(4, 4);
        texture.Format = sourceFormat;

        var action = TextureOptimization.Analyze(
            texture,
            embedded: true,
            hasTransparency: hasTransparency);

        Assert.Equal(targetFormat, action.TargetFormat);
        Assert.Equal(sourceFormat != targetFormat, action.RequiresChanges);
    }

    [Theory]
    [InlineData(false, "dxt1")]
    [InlineData(true, "dxt1")]
    [InlineData(false, "dxt3")]
    [InlineData(true, "dxt3")]
    [InlineData(false, "dxt5")]
    [InlineData(true, "dxt5")]
    public void YtdTextureTransparencyIsDetectedFromDecodedPixels(bool transparent, string compression)
    {
        if (transparent && compression == "dxt1")
        {
            var dxt1Texture = CreateTexture(4, 4);
            dxt1Texture.Format = TextureFormat.D3DFMT_DXT1;
            dxt1Texture.Stride = 8;
            dxt1Texture.Data = new TextureData
            {
                FullData = new byte[] { 0, 0, 255, 255, 255, 255, 255, 255 }
            };

            Assert.True(TextureOptimization.HasTransparency(dxt1Texture));
            return;
        }

        using var image = new MagickImage(
            transparent ? MagickColors.Transparent : MagickColors.White,
            4,
            4);
        image.Settings.SetDefine(MagickFormat.Dds, "compression", compression);
        var texture = DDSIO.GetTexture(image.ToByteArray(MagickFormat.Dds))
            ?? throw new InvalidDataException("Test DDS encoder returned no texture.");

        Assert.Equal(transparent, TextureOptimization.HasTransparency(texture));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArgbYtdTransparencyIsDetected(bool transparent)
    {
        var texture = CreateTexture(4, 4);
        texture.Format = TextureFormat.D3DFMT_A8R8G8B8;
        texture.Stride = 16;
        texture.Data = new TextureData
        {
            FullData = Enumerable.Repeat(transparent ? (byte)0 : byte.MaxValue, 4 * 4 * 4).ToArray()
        };

        Assert.Equal(transparent, TextureOptimization.HasTransparency(texture));
    }

    [Fact]
    public void YtdAssociationRequiresMatchingRelativePathAndBasename()
    {
        const string inputRoot = @"C:\assets";

        Assert.Equal(
            Program.GetAssociationKey(@"C:\assets\vehicles\car.ytd", inputRoot),
            Program.GetAssociationKey(@"C:\assets\vehicles\car.ydd", inputRoot));
        Assert.NotEqual(
            Program.GetAssociationKey(@"C:\assets\vehicles\car.ytd", inputRoot),
            Program.GetAssociationKey(@"C:\assets\props\car.ydd", inputRoot));
    }

    [Fact]
    public void MipmapCountOverTenIsMarkedForReduction()
    {
        var texture = CreateTexture(4096, 4096);
        texture.Levels = 11;

        var action = TextureOptimization.Analyze(texture);

        Assert.True(action.ReduceMipmaps);
        Assert.True(action.RequiresChanges);
    }

    [Fact]
    public void MipmapReductionWritesExactlyTenLevels()
    {
        const int width = 1024;
        const int height = 1024;
        var texture = CreateTexture(width, height);
        texture.Stride = width / 4 * 16;
        texture.Levels = 11;
        texture.Data = new TextureData { FullData = Dxt5MipChain(width, height, 11) };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(10, texture.Levels);
        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
        Assert.NotEmpty(texture.Data.FullData);
    }

    [Theory]
    [InlineData(4096, 2048, 2048, 1024)]
    [InlineData(2048, 4096, 1024, 2048)]
    public void LargeTextureResizeWritesRequiredDimensions(
        int width,
        int height,
        int expectedWidth,
        int expectedHeight)
    {
        var texture = CreateTexture(width, height);
        texture.Stride = checked((ushort)(width / 4 * 16));
        texture.Data = new TextureData { FullData = Dxt5MipChain(width, height, 1) };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(expectedWidth, texture.Width);
        Assert.Equal(expectedHeight, texture.Height);
        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
    }

    [Fact]
    public void MagickConversionProducesAlphaPreservingDxt5Texture()
    {
        var texture = CreateTexture(4, 4);
        texture.Format = TextureFormat.D3DFMT_A8R8G8B8;
        texture.Data = new TextureData
        {
            FullData = Enumerable.Range(0, 4 * 4 * 4)
                .Select(index => (byte)(index * 7))
                .ToArray()
        };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
        Assert.Equal(4, texture.Width);
        Assert.Equal(4, texture.Height);
        Assert.Equal(1, texture.Levels);
        Assert.NotEmpty(texture.Data.FullData);
    }

    [Theory]
    [InlineData(512, 256, 10, 10)]
    [InlineData(1024, 512, 11, 10)]
    public void RectangularArgbMipChainsConvertWithoutZeroSlicePitch(
        int width,
        int height,
        int inputLevels,
        int expectedLevels)
    {
        var texture = CreateTexture(width, height);
        texture.Format = TextureFormat.D3DFMT_A8R8G8B8;
        texture.Levels = checked((byte)inputLevels);
        texture.Data = new TextureData
        {
            FullData = ArgbMipChain(width, height, inputLevels)
        };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
        Assert.Equal(expectedLevels, (int)texture.Levels);
        Assert.Equal(width, (int)texture.Width);
        Assert.Equal(height, (int)texture.Height);
    }

    [Fact]
    public void ResizingDxt1SquareNonPowerOfTwoTexturePreservesItsFormat()
    {
        var texture = CreateTexture(3, 3);
        texture.Format = TextureFormat.D3DFMT_DXT1;
        texture.Stride = 8;
        texture.Data = new TextureData { FullData = new byte[8] };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT1, texture.Format);
        Assert.Equal(4, texture.Width);
        Assert.Equal(4, texture.Height);
    }

    [Fact]
    public void ResizingDxt3TextureUsesMagickSupportedDxt5Encoding()
    {
        var texture = CreateTexture(3, 3);
        texture.Format = TextureFormat.D3DFMT_DXT3;
        texture.Stride = 16;
        texture.Data = new TextureData { FullData = new byte[16] };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
        Assert.Equal(4, texture.Width);
        Assert.Equal(4, texture.Height);
    }

    [Fact]
    public void ResizingAti2TextureProducesDxt5()
    {
        var texture = CreateTexture(3, 3);
        texture.Format = TextureFormat.D3DFMT_ATI2;
        texture.Stride = 16;
        texture.Data = new TextureData { FullData = new byte[16] };
        var action = TextureOptimization.Analyze(texture);

        TextureOptimization.Apply(texture, action);

        Assert.Equal(TextureFormat.D3DFMT_DXT5, texture.Format);
        Assert.Equal(4, texture.Width);
        Assert.Equal(4, texture.Height);
    }

    [Fact]
    public void InvalidAssetsAreLoggedAndDoNotStopTheQueue()
    {
        var root = Path.Combine(Path.GetTempPath(), $"texture-worker-{Guid.NewGuid():N}");
        var input = Path.Combine(root, "input");
        var output = Path.Combine(root, "output");
        Directory.CreateDirectory(Path.Combine(input, "props"));
        Directory.CreateDirectory(Path.Combine(output, "vehicles"));
        var firstSource = Path.Combine(input, "vehicle01.ydr");
        var secondSource = Path.Combine(input, "props", "tree.ytd");
        var staleWorkerTemp = Path.Combine(
            output,
            "vehicles",
            $"car.ydd.{Guid.NewGuid():N}.tmp");
        var unrelatedTemp = Path.Combine(output, "operator-notes.tmp");
        var invalidBytes = new byte[] { 0, 1, 2, 3, 4 };
        File.WriteAllBytes(firstSource, invalidBytes);
        File.WriteAllBytes(secondSource, invalidBytes);
        File.WriteAllBytes(staleWorkerTemp, invalidBytes);
        File.WriteAllBytes(unrelatedTemp, invalidBytes);

        try
        {
            var worker = typeof(TextureOptimization).Assembly.Location;
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "dotnet",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList =
                {
                    worker,
                    "--run",
                    input,
                    output
                }
            }) ?? throw new InvalidOperationException("Could not start worker process.");

            process.StandardInput.WriteLine(JsonSerializer.Serialize(new[] { firstSource, secondSource }));
            process.StandardInput.Close();
            var standardOutput = process.StandardOutput.ReadToEnd();
            var standardError = process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30_000), "Worker process timed out.");
            Assert.True(
                process.ExitCode == 0,
                $"Worker exited with {process.ExitCode}.{Environment.NewLine}{standardOutput}{Environment.NewLine}{standardError}");

            var failedRoot = Path.Combine(output, "Failed");
            var firstFailure = Path.Combine(failedRoot, "vehicle01.ydr");
            var secondFailure = Path.Combine(failedRoot, "props", "tree.ytd");
            Assert.Equal(invalidBytes, File.ReadAllBytes(firstFailure));
            Assert.Equal(invalidBytes, File.ReadAllBytes(secondFailure));
            Assert.Contains("Stage:", File.ReadAllText(Path.Combine(failedRoot, "vehicle01.log")));
            Assert.Contains("System.", File.ReadAllText(Path.Combine(failedRoot, "props", "tree.log")));
            Assert.Contains("\"failedFiles\":2", standardOutput);
            Assert.False(File.Exists(staleWorkerTemp));
            Assert.True(File.Exists(unrelatedTemp));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static Texture CreateTexture(int width, int height) => new()
    {
        Width = checked((ushort)width),
        Height = checked((ushort)height),
        Depth = 1,
        Format = TextureFormat.D3DFMT_DXT5,
        Levels = 1
    };

    private static byte[] Dxt5MipChain(int width, int height, int levels)
    {
        var length = 0;
        for (var level = 0; level < levels; level++)
        {
            length += Math.Max(1, (width + 3) / 4) * Math.Max(1, (height + 3) / 4) * 16;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }

        return new byte[length];
    }

    private static byte[] ArgbMipChain(int width, int height, int levels)
    {
        var length = 0;
        for (var level = 0; level < levels; level++)
        {
            length += checked(width * height * 4);
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }

        return new byte[length];
    }
}
