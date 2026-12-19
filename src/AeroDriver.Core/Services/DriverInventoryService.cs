using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AeroDriver.Core.Helpers;
using AeroDriver.Core.Models;

namespace AeroDriver.Core.Services
{
    /// <summary>
    /// PnPUtil の XML 構造化出力からドライバーパッケージ棚卸しを取得し、
    /// 基準スナップショットの保存・読込・差分計算を行う。
    /// 既定のテキスト出力はローカライズされ変更され得るため、ここでは一切解析しない。
    /// </summary>
    public sealed partial class DriverInventoryService
    {
        internal const long MaxBaselineFileBytes = 16 * 1024 * 1024;

        private readonly PnpUtilDriverSource _pnpUtilDriverSource;

        public DriverInventoryService(PnpUtilDriverSource pnpUtilDriverSource)
        {
            _pnpUtilDriverSource = pnpUtilDriverSource ?? throw new ArgumentNullException(nameof(pnpUtilDriverSource));
        }

        public async Task<DriverInventorySnapshot> CaptureAsync(CancellationToken cancellationToken = default)
        {
            var drivers = await _pnpUtilDriverSource.GetInstalledDriversAsync(cancellationToken).ConfigureAwait(false);
            return DriverInventorySnapshot.FromDrivers(drivers, DateTime.UtcNow);
        }

        public DriverInventoryDiff Compare(
            DriverInventorySnapshot current, DriverInventorySnapshot baseline)
            => DriverInventoryComparer.Compare(current, baseline);

        /// <summary>明示指定が無いときの、ユーザーごとの基準スナップショットの保存先。</summary>
        public static string GetDefaultBaselinePath()
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
                root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(root, "AeroDriver", "driver-package-inventory-baseline.json");
        }

        public async Task SaveSnapshotAsync(
            DriverInventorySnapshot snapshot, string path, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("保存先パスが必要です", nameof(path));

            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var json = JsonSerializer.Serialize(snapshot, InventoryJsonContext.Default.DriverInventorySnapshot);

            // 書き込み途中の停止で基準ファイルを空/前半だけにしないため、
            // 一意な一時ファイルへ書き終えてから置換する(CLAUDE.md 規則9)
            var tempPath = fullPath + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath)) { try { File.Delete(tempPath); } catch { } }
            }
        }

        /// <summary>基準ファイルを読む。未作成なら null、壊れている/未知 schema/上限超過なら例外。</summary>
        public async Task<DriverInventorySnapshot?> LoadSnapshotAsync(
            string path, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("基準ファイルのパスが必要です", nameof(path));

            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath)) return null;

            var json = await BoundedFileReader.ReadUtf8BoundedAsync(
                fullPath, MaxBaselineFileBytes, cancellationToken).ConfigureAwait(false);
            if (json == null)
                throw new InvalidDataException("基準スナップショットが大きすぎます");

            DriverInventorySnapshot? snapshot;
            try
            {
                using var document = JsonDocument.Parse(json);
                ValidatePackagesShape(document.RootElement);
                snapshot = JsonSerializer.Deserialize(
                    document.RootElement, InventoryJsonContext.Default.DriverInventorySnapshot);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("基準スナップショットが JSON として読めません", ex);
            }

            if (snapshot == null || snapshot.SchemaVersion != 1)
                throw new InvalidDataException("未対応の基準スナップショット形式です");
            if (snapshot.Packages == null)
                throw new InvalidDataException("基準スナップショットに Packages 一覧がありません");
            snapshot.Packages.RemoveAll(static package => package == null);
            return snapshot;
        }

        private static void ValidatePackagesShape(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("基準スナップショットのルートがオブジェクトではありません");
            if (!root.TryGetProperty("Packages", out var packages) || packages.ValueKind == JsonValueKind.Null)
                throw new InvalidDataException("基準スナップショットに Packages 一覧がありません");
            if (packages.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("基準スナップショットの Packages が配列ではありません");

            var index = 0;
            foreach (var package in packages.EnumerateArray())
            {
                if (package.ValueKind == JsonValueKind.Null)
                {
                    index++;
                    continue;
                }
                if (package.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"基準スナップショットの Packages[{index}] がオブジェクトではありません");
                if (!package.TryGetProperty("InfName", out var infName)
                    || infName.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(infName.GetString()))
                {
                    throw new InvalidDataException($"基準スナップショットの Packages[{index}] に使用可能な InfName がありません");
                }
                index++;
            }
        }

        [JsonSourceGenerationOptions(WriteIndented = true)]
        [JsonSerializable(typeof(DriverInventorySnapshot))]
        private sealed partial class InventoryJsonContext : JsonSerializerContext { }
    }
}

