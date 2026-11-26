# YRX Texture Optimizer

A Windows desktop utility for scanning GTA V/FiveM asset folders and optimizing
textures embedded in `.ydr`, `.ydd`, `.yft`, and standalone `.ytd` files.

## Architecture

- Tauri v2 hosts the React/TypeScript interface.
- The Rust shell recursively scans files in parallel with Rayon, starts the
  bundled worker, and forwards live worker events to the UI.
- The .NET worker uses CodeWalker.Core to load and rebuild Rockstar resources
  and Magick.NET for DDS conversion, mip reduction, and resizing.
- Processing runs with bounded .NET parallelism; each asset is handled
  independently. Failures are copied into `Output/Failed` with a `.log` file.

## Build prerequisites

- Windows 10/11 with WebView2
- Rust stable and Cargo (via rustup)
- Visual Studio Build Tools with the MSVC C++ workload and Windows SDK
- .NET 11 SDK
- Node.js and npm

## Run and build

```powershell
npm install
npm run tauri -- dev
npm run tauri -- build
```

The Tauri hooks build the frontend and publish the worker as a self-contained
`win-x64` application before development or packaging. The Windows installers
are produced under `src-tauri/target/release/bundle`.

Run the focused processing tests with:

```powershell
dotnet test .\tests\TextureWorker.Tests.csproj
```

## Processing behavior

The output mirrors the input folder structure. Source files are never edited.
Textures already within the requested format, mip, and dimension rules remain
unchanged. A failed asset is preserved under `Output/Failed` using its relative
path, with a sibling log containing the processing stage and exception stack.
After each run, leftover staging files matching the worker's asset-and-GUID
`.tmp` naming pattern are removed; unrelated `.tmp` files are left untouched.

Embedded textures in `.ydr`, `.ydd`, and `.yft` are limited to 512x512 when
square, 512x256 at 2:1, and 256x512 at 1:2. Other aspect ratios are not subject
to these new size caps. Without a matching YTD, embedded formats outside DXT1,
DXT3, and DXT5 default to DXT5. These additional limits do not apply to
standalone `.ytd` textures.

Standalone YTD textures are checked for actual transparent pixels. Transparent
textures are stored as DXT5; opaque textures use DXT1 unless they are already
DXT5, in which case that format is preserved. YTD files are analyzed before
models, and a YTD associates with an embedded model only when their relative
folder and filename match. If any texture in a matching YTD is transparent, all
textures in that model are stored as DXT5. If the matching YTD is opaque,
embedded textures target DXT1 while existing DXT5 textures remain DXT5.

Magick.NET DDS codec support varies by pixel format. If it cannot decode or
encode a texture that requires changes, the containing asset is reported as
failed and preserved rather than writing a potentially corrupt resource.
When a resize or mip rewrite needs recompression, formats supported only by
Magick.NET's DXT5 encoder are recompressed as DXT5. ATI1/BC4 data is expanded
to grayscale pixels before Magick.NET recompression; formats still unsupported
by the DDS codec, such as BC7, are isolated as failed assets.
