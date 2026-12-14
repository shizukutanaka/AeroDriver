using System.Collections.Generic;

namespace AeroDriver.Core.Models
{
    public class DriverInfo
    {
        public string? DeviceID { get; set; }
        public string? DeviceName { get; set; }
        public string? DriverVersion { get; set; }
        public string? DriverProviderName { get; set; }
        public System.DateTime DriverDate { get; set; }
        public string? InfName { get; set; }
        public bool IsWHQLCertified { get; set; }
        public string? DownloadUrl { get; set; }
        public string? HardwareID { get; set; }
        public bool IsGraphicsDriver { get; set; }
        public string? UpdateSource { get; set; }
        public string? InstallerType { get; set; }
        public string? DeviceClass { get; set; }

        /// <summary>
        /// 配布メタデータが示すダウンロードファイルの SHA-256(16進64桁)。
        /// 値がある場合は照合できなければインストールへ進まない。無い場合はこのゲートを適用しない。
        /// </summary>
        public string? ExpectedSha256 { get; set; }

        /// <summary>
        /// Windows Update 配布 URL のコンテンツアドレスに現れる SHA-1(16進40桁)。
        /// 完全性確認の追加ゲートとして使う。真正性は署名検証と Windows のドライバー署名強制が担う。
        /// </summary>
        public string? ExpectedSha1 { get; set; }

        /// <summary>カタログ検索等で使う内部ID（Windows Update Catalog の updateId 等）</summary>
        public string? Id { get; set; }

        /// <summary>
        /// ベータ（プレリリース）版のドライバーかどうか。
        /// Windows Update 経由の場合は WUA の <c>IUpdate::IsBeta</c> をそのまま反映します。
        /// WHQL認定の有無とは別概念です（非WHQLでも製品版のドライバーは存在するため、
        /// <see cref="IsWHQLCertified"/> が false であることをベータの判定に使ってはいけません）。
        /// 判定材料が無いソースでは false のままになります。
        /// </summary>
        public bool IsBeta { get; set; }
    }

    public class DriverDetailInfo : DriverInfo
    {
        public string? DriverPath { get; set; }
        public long DriverSize { get; set; }
        public string? Description { get; set; }
        public string? Status { get; set; }

        /// <summary>
        /// Win32_PnPEntity.ConfigManagerErrorCode に基づくデバイス状態。
        /// 0: 不明（コード取得不可）, 1: 正常（コード0）, 3: エラー（0/22以外の非0コード）,
        /// 4: 無効（コード22＝ユーザーにより無効化）。
        /// 2（警告）は ConfigManagerErrorCode に対応する概念が存在しないため未使用。
        /// </summary>
        public int StatusInfo { get; set; }

        public string? ClassGuid { get; set; }
        public string? Manufacturer { get; set; }
        public string? InfContent { get; set; }
        public Dictionary<string, string> Properties { get; set; } = new();
        public CertificateInfo? CertificateInfo { get; set; }
    }

    public class CertificateInfo
    {
        public string? Issuer { get; set; }
        public string? Subject { get; set; }
        public string? ValidFrom { get; set; }
        public string? ValidTo { get; set; }

        /// <summary>
        /// 証明書チェーンがローカルマシンの信頼されたルートまで構築できたか。
        /// WHQL/WHCP固有の検証(EKU OID、Microsoft署名用中間CAへのピン留め等)は行っていない
        /// ため、これ単独では「WHQL認定済み」を意味しない。WHQL認定の判定には
        /// <see cref="DriverInfo.IsWHQLCertified"/>(Win32_PnPSignedDriver.IsSigned由来)を使うこと。
        /// </summary>
        public bool IsTrustedChain { get; set; }
    }
}
