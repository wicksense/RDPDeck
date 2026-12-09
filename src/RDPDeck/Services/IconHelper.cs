using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RDPDeck.Core.Icons;
using RDPDeck.Core.Models;
using RDPDeck.Core.Validation;

namespace RDPDeck.Services;

public static class IconHelper
{
    private static readonly Dictionary<string, string> BuiltInPaths = new(StringComparer.Ordinal)
    {
        // Crisp 24x24 Fluent-style vector geometries
        ["computer"] = "M3,5 C3,3.9 3.9,3 5,3 L19,3 C20.1,3 21,3.9 21,5 L21,15 C21,16.1 20.1,17 19,17 L14,17 L14,19 L17,19 L17,21 L7,21 L7,19 L10,19 L10,17 L5,17 C3.9,17 3,16.1 3,15 Z M5,5 L5,15 L19,15 L19,5 Z",
        ["server"] = "M4,4 C4,2.9 4.9,2 6,2 L18,2 C19.1,2 20,2.9 20,4 L20,8 C20,9.1 19.1,10 18,10 L6,10 C4.9,10 4,9.1 4,8 Z M6,4 L6,8 L18,8 L18,4 Z M7,5.2 A0.8,0.8 0 1 0 8.6,5.2 A0.8,0.8 0 1 0 7,5.2 Z M4,14 C4,12.9 4.9,12 6,12 L18,12 C19.1,12 20,12.9 20,14 L20,18 C20,19.1 19.1,20 18,20 L6,20 C4.9,20 4,19.1 4,18 Z M6,14 L6,18 L18,18 L18,14 Z M7,15.2 A0.8,0.8 0 1 0 8.6,15.2 A0.8,0.8 0 1 0 7,15.2 Z",
        ["vm"] = "M12,2 L21,7 L21,17 L12,22 L3,17 L3,7 Z M12,4.3 L5.5,7.9 L12,11.5 L18.5,7.9 Z M5,9.8 L5,15.8 L11,19.1 L11,13.1 Z M19,9.8 L13,13.1 L13,19.1 L19,15.8 Z",
        ["laptop"] = "M4,5 C4,3.9 4.9,3 6,3 L18,3 C19.1,3 20,3.9 20,5 L20,15 L22,15 L22,17 C22,18.1 21.1,19 20,19 L4,19 C2.9,19 2,18.1 2,17 L2,15 L4,15 Z M6,5 L6,15 L18,15 L18,5 Z",
        ["workstation"] = "M2,5 C2,3.9 2.9,3 4,3 L14,3 C15.1,3 16,3.9 16,5 L16,13 C16,14.1 15.1,15 14,15 L10,15 L10,17 L12,17 L12,19 L6,19 L6,17 L8,17 L8,15 L4,15 C2.9,15 2,14.1 2,13 Z M4,5 L4,13 L14,13 L14,5 Z M18,4 L21,4 C21.6,4 22,4.4 22,5 L22,19 C22,19.6 21.6,20 21,20 L18,20 C17.4,20 17,19.6 17,19 L17,5 C17,4.4 17.4,4 18,4 Z M19,6 L19,18 L20,18 L20,6 Z",
        ["cloud"] = "M6.5,19 C4,19 2,17 2,14.5 C2,12.2 3.7,10.3 5.9,10 C6.6,6.6 9.6,4 13.2,4 C17.1,4 20.3,7.1 20.5,11 C21.9,11.6 23,13 23,14.7 C23,17.1 21.1,19 18.7,19 Z M6.5,17 L18.7,17 C20,17 21,16 21,14.7 C21,13.5 20.1,12.5 18.9,12.4 L18.5,12.3 L18.5,11.3 C18.5,8.4 16.1,6 13.2,6 C10.6,6 8.3,7.9 7.8,10.5 L7.6,11.8 L6.3,12 C5,12.1 4,13.2 4,14.5 C4,15.9 5.1,17 6.5,17 Z",
        ["terminal"] = "M3,5 C3,3.9 3.9,3 5,3 L19,3 C20.1,3 21,3.9 21,5 L21,19 C21,20.1 20.1,21 19,21 L5,21 C3.9,21 3,20.1 3,19 Z M5,5 L5,19 L19,19 L19,5 Z M7.5,8.5 L11.5,12 L7.5,15.5 L6.2,14.1 L8.6,12 L6.2,9.9 Z M12,15 L17,15 L17,17 L12,17 Z",
        ["database"] = "M12,3 C7.6,3 4,4.6 4,6.5 L4,17.5 C4,19.4 7.6,21 12,21 C16.4,21 20,19.4 20,17.5 L20,6.5 C20,4.6 16.4,3 12,3 Z M12,5 C15.5,5 18,6 18,6.5 C18,7 15.5,8 12,8 C8.5,8 6,7 6,6.5 C6,6 8.5,5 12,5 Z M6,9.2 C7.5,9.8 9.7,10.2 12,10.2 C14.3,10.2 16.5,9.8 18,9.2 L18,12 C18,12.5 15.5,13.5 12,13.5 C8.5,13.5 6,12.5 6,12 Z M6,14.7 C7.5,15.3 9.7,15.7 12,15.7 C14.3,15.7 16.5,15.3 18,14.7 L18,17.5 C18,18 15.5,19 12,19 C8.5,19 6,18 6,17.5 Z",
        ["network"] = "M10,3 L14,3 L14,7 L10,7 Z M11,7 L13,7 L13,11 L19,11 L19,15 L17,15 L17,13 L13,13 L13,15 L11,15 L11,13 L7,13 L7,15 L5,15 L5,11 L11,11 Z M3,15 L9,15 L9,21 L3,21 Z M15,15 L21,15 L21,21 L15,21 Z M5,17 L5,19 L7,19 L7,17 Z M17,17 L17,19 L19,19 L19,17 Z",
        ["shield"] = "M12,2 L20,5.5 L20,11.5 C20,16.5 16.6,20.8 12,22 C7.4,20.8 4,16.5 4,11.5 L4,5.5 Z M12,4.2 L6,6.8 L6,11.5 C6,15.4 8.6,18.9 12,19.9 C15.4,18.9 18,15.4 18,11.5 L18,6.8 Z M10.6,15.2 L7.8,12.4 L9.2,11 L10.6,12.4 L14.8,8.2 L16.2,9.6 Z"
    };

    private static readonly Dictionary<string, Geometry> ParsedCache = new(StringComparer.Ordinal);

    public static Geometry GetBuiltInGeometry(string? iconKey)
    {
        var key = BuiltInIcons.IsBuiltIn(iconKey) ? iconKey! : BuiltInIcons.DefaultIconKey;
        if (ParsedCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var pathData = BuiltInPaths.TryGetValue(key, out var data) ? data : BuiltInPaths[BuiltInIcons.DefaultIconKey];
        var geometry = Geometry.Parse(pathData);
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        ParsedCache[key] = geometry;
        return geometry;
    }

    public static ImageSource? TryLoadCustomIcon(string? iconKey, IEnumerable<CustomIconAsset> customIcons)
    {
        var assetId = BuiltInIcons.ExtractCustomAssetId(iconKey);
        if (string.IsNullOrEmpty(assetId))
        {
            return null;
        }

        var asset = customIcons.FirstOrDefault(i => string.Equals(i.Id, assetId, StringComparison.Ordinal));
        if (asset is null || string.IsNullOrWhiteSpace(asset.DataBase64))
        {
            return null;
        }

        return DecodeBase64Image(asset.DataBase64);
    }

    public static ImageSource? DecodeBase64Image(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64);
            var validation = EndpointParser.ValidateCustomIconBytesDetailed(bytes);
            if (!validation.IsValid || validation.Width <= 0 || validation.Height <= 0)
            {
                return null;
            }

            // H-001: Bound BOTH decode dimensions (aspect-preserving, max 64x64) so extreme aspect
            // ratios or compressed image payloads cannot expand into large decoded bitmaps.
            const int maxDecodeDim = 64;
            int decodeWidth;
            int decodeHeight;
            if (validation.Width >= validation.Height)
            {
                decodeWidth = Math.Min(validation.Width, maxDecodeDim);
                decodeHeight = Math.Max(1, (int)Math.Round(validation.Height * (decodeWidth / (double)validation.Width)));
            }
            else
            {
                decodeHeight = Math.Min(validation.Height, maxDecodeDim);
                decodeWidth = Math.Max(1, (int)Math.Round(validation.Width * (decodeHeight / (double)validation.Height)));
            }

            using var stream = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = decodeWidth;
            bitmap.DecodePixelHeight = decodeHeight;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }
}
