using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

namespace S8Cam;

/// <summary>
/// Кинематографический 3D LUT (.cube) движок с трилинейной интерполяцией на CPU и упаковкой RGBA8 для D3D11 Texture3D.
/// Включает 3 встроенных студийных 3D LUT пресета (Kodak 2383, ARRI Warm 709, Nordic Clean).
/// </summary>
public sealed class CubeLut3D {
    public string Title { get; }
    public string SourceKey { get; }
    public int Size { get; }
    // Плоский массив float RGB [Size * Size * Size * 3], индексация: ((b * Size + g) * Size + r) * 3
    private readonly float[] table;
    // Готовый RGBA8 буфер [Size * Size * Size * 4] для загрузки в ID3D11Texture3D
    public byte[] Rgba3DData { get; }

    public CubeLut3D(string sourceKey, string title, int size, float[] rgbTable) {
        if (size is < 2 or > 65) throw new ArgumentOutOfRangeException(nameof(size), "LUT 3D size must be 2..65");
        if (rgbTable.Length != size * size * size * 3)
            throw new ArgumentException("Invalid RGB table size for 3D LUT");

        SourceKey = sourceKey;
        Title = title;
        Size = size;
        table = rgbTable;
        Rgba3DData = new byte[size * size * size * 4];
        int pixels = size * size * size;
        for (int i = 0; i < pixels; i++) {
            Rgba3DData[i * 4] = (byte)Math.Clamp((int)MathF.Round(rgbTable[i * 3] * 255f), 0, 255);
            Rgba3DData[i * 4 + 1] = (byte)Math.Clamp((int)MathF.Round(rgbTable[i * 3 + 1] * 255f), 0, 255);
            Rgba3DData[i * 4 + 2] = (byte)Math.Clamp((int)MathF.Round(rgbTable[i * 3 + 2] * 255f), 0, 255);
            Rgba3DData[i * 4 + 3] = 255;
        }
    }

    private static volatile CubeLut3D? cachedLut;

    public static CubeLut3D? GetOrLoad(string? pathOrPreset) {
        if (string.IsNullOrWhiteSpace(pathOrPreset) || pathOrPreset == "none") return null;
        var current = cachedLut;
        if (current != null && string.Equals(current.SourceKey, pathOrPreset, StringComparison.OrdinalIgnoreCase)) {
            return current;
        }
        try {
            CubeLut3D loaded = pathOrPreset.ToLowerInvariant() switch {
                "builtin:kodak2383" => CreateBuiltInKodak2383(),
                "builtin:arri_warm" => CreateBuiltInArriWarm(),
                "builtin:nordic_clean" => CreateBuiltInNordicClean(),
                _ => File.Exists(pathOrPreset) ? ParseCubeFile(pathOrPreset) : null!
            };
            if (loaded != null) {
                cachedLut = loaded;
            }
            return loaded;
        } catch {
            return null;
        }
    }

    public static CubeLut3D ParseCubeText(string cubeContent, string sourceKey = "memory.cube") {
        string title = Path.GetFileNameWithoutExtension(sourceKey);
        int size = 0;
        float domainMinR = 0f, domainMinG = 0f, domainMinB = 0f;
        float domainMaxR = 1f, domainMaxG = 1f, domainMaxB = 1f;
        float[]? data = null;
        int writeIdx = 0;

        using var reader = new StringReader(cubeContent);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) != null) {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;

            if (line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase)) {
                int q1 = line.IndexOf('"');
                int q2 = line.LastIndexOf('"');
                if (q1 >= 0 && q2 > q1) title = line[(q1 + 1)..q2];
                continue;
            }
            if (line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase)) {
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sz)) {
                    if (sz is < 2 or > 65) throw new InvalidDataException($"Unsupported LUT_3D_SIZE: {sz}");
                    size = sz;
                    data = new float[size * size * size * 3];
                }
                continue;
            }
            if (line.StartsWith("LUT_1D_SIZE", StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidDataException("Only 3D .cube LUT files are supported");
            }
            if (line.StartsWith("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase)) {
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4) {
                    float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out domainMinR);
                    float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out domainMinG);
                    float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out domainMinB);
                }
                continue;
            }
            if (line.StartsWith("DOMAIN_MAX", StringComparison.OrdinalIgnoreCase)) {
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 4) {
                    float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out domainMaxR);
                    float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out domainMaxG);
                    float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out domainMaxB);
                }
                continue;
            }
            if (char.IsLetter(line[0])) continue;

            if (data == null) continue;
            var nums = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (nums.Length >= 3 && writeIdx + 3 <= data.Length &&
                float.TryParse(nums[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) &&
                float.TryParse(nums[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) &&
                float.TryParse(nums[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b)) {
                float spanR = Math.Max(1e-5f, domainMaxR - domainMinR);
                float spanG = Math.Max(1e-5f, domainMaxG - domainMinG);
                float spanB = Math.Max(1e-5f, domainMaxB - domainMinB);
                data[writeIdx++] = Math.Clamp((r - domainMinR) / spanR, 0f, 1f);
                data[writeIdx++] = Math.Clamp((g - domainMinG) / spanG, 0f, 1f);
                data[writeIdx++] = Math.Clamp((b - domainMinB) / spanB, 0f, 1f);
            }
        }

        if (size < 2 || data == null || writeIdx != data.Length) {
            throw new InvalidDataException($"Incomplete .cube 3D LUT data ({writeIdx / 3} entries)");
        }
        return new CubeLut3D(sourceKey, title, size, data);
    }

    public static CubeLut3D ParseCubeFile(string filePath) =>
        ParseCubeText(File.ReadAllText(filePath), filePath);

    private static readonly ParallelOptions LutParallelOptions = new() { MaxDegreeOfParallelism = 2 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe void ApplyPixel(ref byte r, ref byte g, ref byte b, float strength) {
        if (strength <= 0.001f) return;
        if (strength > 1f) strength = 1f;
        fixed (float* t = table) {
            ApplyPixelFast(t, Size, ref r, ref g, ref b, strength);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ApplyPixelFast(float* t, int size, ref byte r, ref byte g, ref byte b, float strength) {
        int maxIdx = size - 1;
        float scale = maxIdx * (1f / 255.0f);
        float rf = r * scale;
        float gf = g * scale;
        float bf = b * scale;

        int r0 = (int)rf; int r1 = r0 < maxIdx ? r0 + 1 : maxIdx; float dr = rf - r0;
        int g0 = (int)gf; int g1 = g0 < maxIdx ? g0 + 1 : maxIdx; float dg = gf - g0;
        int b0 = (int)bf; int b1 = b0 < maxIdx ? b0 + 1 : maxIdx; float db = bf - b0;

        int strideG = size * 3;
        int strideB = size * strideG;
        int b0Off = b0 * strideB;
        int b1Off = b1 * strideB;
        int g0Off = g0 * strideG;
        int g1Off = g1 * strideG;
        int r0Off = r0 * 3;
        int r1Off = r1 * 3;

        float* p000 = t + b0Off + g0Off + r0Off;
        float* p100 = t + b0Off + g0Off + r1Off;
        float* p010 = t + b0Off + g1Off + r0Off;
        float* p110 = t + b0Off + g1Off + r1Off;
        float* p001 = t + b1Off + g0Off + r0Off;
        float* p101 = t + b1Off + g0Off + r1Off;
        float* p011 = t + b1Off + g1Off + r0Off;
        float* p111 = t + b1Off + g1Off + r1Off;

        // Развёрнутая трилинейная интерполяция по R, G, B без MathF.Round и проверок границ массива
        float c00R = p000[0] + (p100[0] - p000[0]) * dr;
        float c10R = p010[0] + (p110[0] - p010[0]) * dr;
        float c01R = p001[0] + (p101[0] - p001[0]) * dr;
        float c11R = p011[0] + (p111[0] - p011[0]) * dr;
        float mapR = ((c00R + (c10R - c00R) * dg) + ((c01R + (c11R - c01R) * dg) - (c00R + (c10R - c00R) * dg)) * db) * 255.0f;

        float c00G = p000[1] + (p100[1] - p000[1]) * dr;
        float c10G = p010[1] + (p110[1] - p010[1]) * dr;
        float c01G = p001[1] + (p101[1] - p001[1]) * dr;
        float c11G = p011[1] + (p111[1] - p011[1]) * dr;
        float mapG = ((c00G + (c10G - c00G) * dg) + ((c01G + (c11G - c01G) * dg) - (c00G + (c10G - c00G) * dg)) * db) * 255.0f;

        float c00B = p000[2] + (p100[2] - p000[2]) * dr;
        float c10B = p010[2] + (p110[2] - p010[2]) * dr;
        float c01B = p001[2] + (p101[2] - p001[2]) * dr;
        float c11B = p011[2] + (p111[2] - p011[2]) * dr;
        float mapB = ((c00B + (c10B - c00B) * dg) + ((c01B + (c11B - c01B) * dg) - (c00B + (c10B - c00B) * dg)) * db) * 255.0f;

        int nr = (int)(r + (mapR - r) * strength + 0.5f);
        int ng = (int)(g + (mapG - g) * strength + 0.5f);
        int nb = (int)(b + (mapB - b) * strength + 0.5f);
        r = (byte)(nr < 0 ? 0 : (nr > 255 ? 255 : nr));
        g = (byte)(ng < 0 ? 0 : (ng > 255 ? 255 : ng));
        b = (byte)(nb < 0 ? 0 : (nb > 255 ? 255 : nb));
    }

    public unsafe void ApplyBgraFrame(byte[] bgra, int width, int height, float strength) {
        if (strength <= 0.001f || bgra.Length < width * height * 4) return;
        float clampedStrength = strength > 1f ? 1f : strength;
        int stride = width * 4;
        int size = Size;
        fixed (byte* pBgra = bgra)
        fixed (float* pTable = table) {
            nint bgraAddr = (nint)pBgra;
            nint tableAddr = (nint)pTable;
            Parallel.For(0, height, LutParallelOptions, y => {
                byte* row = (byte*)bgraAddr + y * stride;
                float* t = (float*)tableAddr;
                for (int x = 0; x < width; x++) {
                    byte* px = row + (x << 2);
                    byte b = px[0];
                    byte g = px[1];
                    byte r = px[2];
                    ApplyPixelFast(t, size, ref r, ref g, ref b, clampedStrength);
                    px[0] = b;
                    px[1] = g;
                    px[2] = r;
                }
            });
        }
    }

    private static float SmoothContrast(float x, float contrast) {
        float centered = x - 0.5f;
        return Math.Clamp(0.5f + centered * contrast - 0.12f * centered * centered * centered, 0f, 1f);
    }

    public static CubeLut3D CreateBuiltInKodak2383() {
        const int sz = 17;
        var data = new float[sz * sz * sz * 3];
        int p = 0;
        for (int bi = 0; bi < sz; bi++) {
            float b = bi / (float)(sz - 1);
            for (int gi = 0; gi < sz; gi++) {
                float g = gi / (float)(sz - 1);
                for (int ri = 0; ri < sz; ri++) {
                    float r = ri / (float)(sz - 1);
                    float luma = 0.299f * r + 0.587f * g + 0.114f * b;
                    float shadowWeight = MathF.Pow(1f - luma, 1.8f);
                    float highlightWeight = MathF.Pow(luma, 1.6f);

                    float nr = SmoothContrast(r, 1.14f) - 0.035f * shadowWeight + 0.045f * highlightWeight;
                    float ng = SmoothContrast(g, 1.12f) + 0.010f * shadowWeight + 0.020f * highlightWeight;
                    float nb = SmoothContrast(b, 1.10f) + 0.050f * shadowWeight - 0.045f * highlightWeight;

                    data[p++] = Math.Clamp(nr, 0f, 1f);
                    data[p++] = Math.Clamp(ng, 0f, 1f);
                    data[p++] = Math.Clamp(nb, 0f, 1f);
                }
            }
        }
        return new CubeLut3D("builtin:kodak2383", "Kodak 2383 Print Film", sz, data);
    }

    public static CubeLut3D CreateBuiltInArriWarm() {
        const int sz = 17;
        var data = new float[sz * sz * sz * 3];
        int p = 0;
        for (int bi = 0; bi < sz; bi++) {
            float b = bi / (float)(sz - 1);
            for (int gi = 0; gi < sz; gi++) {
                float g = gi / (float)(sz - 1);
                for (int ri = 0; ri < sz; ri++) {
                    float r = ri / (float)(sz - 1);
                    // Мягкий кинематографический roll-off светов
                    float RollOff(float v) => v > 0.75f ? 0.75f + (v - 0.75f) * 0.78f : v;
                    float nr = RollOff(SmoothContrast(r, 1.07f) * 1.04f + 0.012f);
                    float ng = RollOff(SmoothContrast(g, 1.06f) * 1.01f + 0.005f);
                    float nb = RollOff(SmoothContrast(b, 1.05f) * 0.94f);

                    data[p++] = Math.Clamp(nr, 0f, 1f);
                    data[p++] = Math.Clamp(ng, 0f, 1f);
                    data[p++] = Math.Clamp(nb, 0f, 1f);
                }
            }
        }
        return new CubeLut3D("builtin:arri_warm", "ARRI Alexa Rec.709 Warm", sz, data);
    }

    public static CubeLut3D CreateBuiltInNordicClean() {
        const int sz = 17;
        var data = new float[sz * sz * sz * 3];
        int p = 0;
        for (int bi = 0; bi < sz; bi++) {
            float b = bi / (float)(sz - 1);
            for (int gi = 0; gi < sz; gi++) {
                float g = gi / (float)(sz - 1);
                for (int ri = 0; ri < sz; ri++) {
                    float r = ri / (float)(sz - 1);
                    float luma = 0.299f * r + 0.587f * g + 0.114f * b;
                    // Лёгкий подъём точки чёрного (матовая бумага) и прохладная чистота светов
                    float nr = 0.02f + SmoothContrast(r, 1.05f) * 0.95f;
                    float ng = 0.02f + SmoothContrast(g, 1.06f) * 0.97f;
                    float nb = 0.025f + SmoothContrast(b, 1.08f) * 0.99f;
                    // Деликатное снижение перенасыщенности
                    nr = luma + (nr - luma) * 0.88f;
                    ng = luma + (ng - luma) * 0.88f;
                    nb = luma + (nb - luma) * 0.92f;

                    data[p++] = Math.Clamp(nr, 0f, 1f);
                    data[p++] = Math.Clamp(ng, 0f, 1f);
                    data[p++] = Math.Clamp(nb, 0f, 1f);
                }
            }
        }
        return new CubeLut3D("builtin:nordic_clean", "Nordic Atelier Daylight", sz, data);
    }
}
