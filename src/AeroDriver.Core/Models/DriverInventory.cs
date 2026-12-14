using System;
using System.Collections.Generic;
using System.Linq;

namespace AeroDriver.Core.Models
{
    /// <summary>
    /// ドライバーストア内の1つのドライバーパッケージを、基準スナップショット比較用に
    /// 正規化したもの。pnputil の表示用文字列ではなく、XML 構造化出力から写した値だけを持つ。
    /// </summary>
    public sealed class DriverInventoryEntry
    {
        public string? InfName { get; set; }
        public string? DriverProviderName { get; set; }
        public string? DeviceClass { get; set; }
        public string? DriverVersion { get; set; }
        public DateTime DriverDate { get; set; }
        public bool IsWHQLCertified { get; set; }
    }

    /// <summary>
    /// ある時点のドライバーパッケージ棚卸し。差分の基準としてファイルに永続化する。
    /// </summary>
    public sealed class DriverInventorySnapshot
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTime CapturedAtUtc { get; set; }
        public List<DriverInventoryEntry> Packages { get; set; } = new();

        /// <summary>
        /// pnputil から既に構造化形式で読み出したドライバー一覧を、比較しやすい
        /// 正規順序のスナップショットに変換する。公開 INF 名の大文字小文字だけは無視する。
        /// </summary>
        public static DriverInventorySnapshot FromDrivers(
            IEnumerable<DriverInfo> drivers, DateTime capturedAtUtc)
        {
            ArgumentNullException.ThrowIfNull(drivers);

            // 公開 INF 名はドライバーストア内で一意という前提のキー。外部入力なので、
            // 重複が混入しても例外で棚卸し全体を止めず、決定的に最初の1件を残す
            var byInfName = new Dictionary<string, DriverInventoryEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var driver in drivers)
            {
                if (string.IsNullOrWhiteSpace(driver.InfName)) continue;
                if (byInfName.ContainsKey(driver.InfName)) continue;

                byInfName[driver.InfName] = new DriverInventoryEntry
                {
                    InfName = driver.InfName,
                    DriverProviderName = driver.DriverProviderName,
                    DeviceClass = driver.DeviceClass,
                    DriverVersion = driver.DriverVersion,
                    DriverDate = driver.DriverDate.Date,
                    IsWHQLCertified = driver.IsWHQLCertified,
                };
            }

            return new DriverInventorySnapshot
            {
                SchemaVersion = 1,
                CapturedAtUtc = capturedAtUtc,
                Packages = byInfName.Values
                    .OrderBy(p => p.InfName, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            };
        }
    }

    /// <summary>基準と現在の両方にあるが内容が変わったパッケージ。</summary>
    public sealed class DriverInventoryChange
    {
        public DriverInventoryEntry Baseline { get; set; } = new();
        public DriverInventoryEntry Current { get; set; } = new();
    }

    /// <summary>
    /// 基準スナップショットとの差分。ここに無いことは「パッケージが存在しない証拠」ではなく、
    /// あくまで「基準取得時から変化が観測されなかった」ことだけを意味する。
    /// </summary>
    public sealed class DriverInventoryDiff
    {
        public List<DriverInventoryEntry> Added { get; set; } = new();
        public List<DriverInventoryEntry> Removed { get; set; } = new();
        public List<DriverInventoryChange> Changed { get; set; } = new();

        public bool HasChanges => Added.Count != 0 || Removed.Count != 0 || Changed.Count != 0;
    }
}
