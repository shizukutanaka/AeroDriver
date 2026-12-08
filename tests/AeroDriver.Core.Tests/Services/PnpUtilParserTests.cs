using AeroDriver.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

/// <summary>
/// PnpUtilDriverSource のパーサーロジックをテストします。
/// OS 依存なし・ネットワーク不要。
/// </summary>
public class PnpUtilParserTests
{
    // pnputil /enum-drivers /all の典型的な出力（英語 Windows 10/11）
    private const string SampleOutput = """
        Microsoft PnP Utility

        Published Name:     oem0.inf
        Original Name:      nvlddmkm.inf
        Provider Name:      NVIDIA
        Class Name:         Display adapters
        Class GUID:         {4D36E968-E325-11CE-BFC1-08002BE10318}
        Driver Version:     10/27/2023 31.0.15.3699
        Signer Name:        Microsoft Windows Hardware Compatibility Publisher

        Published Name:     oem1.inf
        Original Name:      netathr10x.inf
        Provider Name:      Qualcomm
        Class Name:         Network adapters
        Class GUID:         {4D36E972-E325-11CE-BFC1-08002BE10318}
        Driver Version:     09/01/2022 12.0.0.1
        Signer Name:        Microsoft Windows Hardware Compatibility Publisher

        Published Name:     oem2.inf
        Original Name:      custom_unsigned.inf
        Provider Name:      SomeVendor
        Class Name:         Unknown
        Class GUID:         {00000000-0000-0000-0000-000000000000}
        Driver Version:     01/01/2020 1.0.0.0
        Signer Name:

        """;

    // pnputil /enum-drivers の出力（日本語 Windows 11。ラベルは表示言語で変わる）
    private const string JapaneseSampleOutput = """
        Microsoft PnP ユーティリティ

        公開名:     oem15.inf
        元の名前:      usbinterface.inf
        プロバイダー名:      Goodix
        クラス名:         Biometric
        クラス GUID:         {53d29ef7-377c-4d14-864b-eb3a85769359}
        ドライバー バージョン:     08/02/2019 2.0.53.220
        署名者名:        Microsoft Windows Hardware Compatibility Publisher
        属性:        Universal

        公開名:     oem16.inf
        元の名前:      custom_unsigned.inf
        プロバイダー名:      SomeVendor
        クラス名:         Unknown
        クラス GUID:         {00000000-0000-0000-0000-000000000000}
        ドライバー バージョン:     01/01/2020 1.0.0.0
        署名者名:

        """;

    // pnputil /enum-drivers /format xml の構造化出力。要素名はローカライズされない
    private const string XmlSampleOutput = """
        <?xml version="1.0" encoding="utf-8"?>
        <pnputil>
          <Driver DriverName="oem0.inf">
            <OriginalName>nvlddmkm.inf</OriginalName>
            <ProviderName>NVIDIA</ProviderName>
            <ClassName>Display adapters</ClassName>
            <ClassGuid>{4D36E968-E325-11CE-BFC1-08002BE10318}</ClassGuid>
            <DriverVersion>10/27/2023 31.0.15.3699</DriverVersion>
            <SignerName>Microsoft Windows Hardware Compatibility Publisher</SignerName>
          </Driver>
          <Driver DriverName="oem2.inf">
            <OriginalName>custom_unsigned.inf</OriginalName>
            <ProviderName>SomeVendor</ProviderName>
            <ClassName>Unknown</ClassName>
            <ClassGuid>{00000000-0000-0000-0000-000000000000}</ClassGuid>
            <DriverVersion>01/01/2020 1.0.0.0</DriverVersion>
            <SignerName></SignerName>
          </Driver>
        </pnputil>
        """;

    [Fact]
    public void ParseOutput_ReturnsCorrectCount()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(SampleOutput);
        drivers.Should().HaveCount(3);
    }

    [Fact]
    public void ParseOutput_ExtractsDriverVersion()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(SampleOutput);
        drivers[0].DriverVersion.Should().Be("31.0.15.3699");
    }

    [Fact]
    public void ParseOutput_ExtractsDriverDate()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(SampleOutput);
        drivers[0].DriverDate.Should().Be(new DateTime(2023, 10, 27));
    }

    [Fact]
    public void ParseOutput_ExtractsProviderName()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(SampleOutput);
        drivers[0].DriverProviderName.Should().Be("NVIDIA");
        drivers[1].DriverProviderName.Should().Be("Qualcomm");
    }

    [Fact]
    public void ParseOutput_DetectsWhqlSignedDriver()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(SampleOutput);
        drivers[0].IsWHQLCertified.Should().BeTrue();
        drivers[1].IsWHQLCertified.Should().BeTrue();
        drivers[2].IsWHQLCertified.Should().BeFalse(); // 空の Signer
    }

    [Fact]
    public void ParseOutput_ExtractsInfName()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(SampleOutput);
        drivers[0].InfName.Should().Be("oem0.inf");
    }

    [Fact]
    public void ParseOutput_JapaneseLabels_ReturnsEntriesAndFields()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(JapaneseSampleOutput);

        drivers.Should().HaveCount(2);
        drivers[0].InfName.Should().Be("oem15.inf");
        drivers[0].DriverProviderName.Should().Be("Goodix");
        drivers[0].DeviceClass.Should().Be("Biometric");
        drivers[0].DriverVersion.Should().Be("2.0.53.220");
        drivers[0].DriverDate.Should().Be(new DateTime(2019, 8, 2));
        drivers[0].IsWHQLCertified.Should().BeTrue();
        drivers[1].InfName.Should().Be("oem16.inf");
        drivers[1].IsWHQLCertified.Should().BeFalse();
    }

    [Fact]
    public void ParseOutput_LegacyTextLayout_ReturnsEntry()
    {
        const string legacyOutput = """
            Published name :     oem8.inf
            Driver package provider :      HP
            Class :         Monitors
            Driver date and version :     07/25/2013 2.2.0.0
            Signer name :        Microsoft Windows Hardware Compatibility Publisher

            """;

        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(legacyOutput);

        drivers.Should().HaveCount(1);
        drivers[0].InfName.Should().Be("oem8.inf");
        drivers[0].DriverProviderName.Should().Be("HP");
        drivers[0].DeviceClass.Should().Be("Monitors");
        drivers[0].DriverVersion.Should().Be("2.2.0.0");
        drivers[0].DriverDate.Should().Be(new DateTime(2013, 7, 25));
    }

    [Fact]
    public void ParseOutput_OriginalInfNameWithSpaces_KeepsProviderAndClassPositions()
    {
        const string output = """
            Published Name:     oem9.inf
            Original Name:      vendor utility.inf
            Provider Name:      Contoso Ltd.
            Class Name:         System devices
            Class GUID:         {4D36E97D-E325-11CE-BFC1-08002BE10318}
            Driver Version:     03/04/2024 5.6.7.8
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            """;

        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(output);

        drivers.Should().HaveCount(1);
        drivers[0].InfName.Should().Be("oem9.inf");
        drivers[0].DriverProviderName.Should().Be("Contoso Ltd.");
        drivers[0].DeviceClass.Should().Be("System devices");
        drivers[0].DriverVersion.Should().Be("5.6.7.8");
    }

    [Fact]
    public void ParseOutput_Xml_ReturnsEntriesAndFields()
    {
        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(XmlSampleOutput);

        drivers.Should().HaveCount(2);
        drivers[0].InfName.Should().Be("oem0.inf");
        drivers[0].DriverProviderName.Should().Be("NVIDIA");
        drivers[0].DeviceClass.Should().Be("Display adapters");
        drivers[0].DriverVersion.Should().Be("31.0.15.3699");
        drivers[0].DriverDate.Should().Be(new DateTime(2023, 10, 27));
        drivers[0].IsWHQLCertified.Should().BeTrue();
        drivers[1].InfName.Should().Be("oem2.inf");
        drivers[1].IsWHQLCertified.Should().BeFalse();
    }

    [Fact]
    public void ParseOutput_XmlSeparateVersionAndDate_ReturnsVersionAndDate()
    {
        const string xml = """
            <pnputil>
              <Driver>
                <PublishedName>oem3.inf</PublishedName>
                <ProviderName>Intel</ProviderName>
                <ClassName>Network adapters</ClassName>
                <Version>12.1.2.3</Version>
                <Date>02/03/2024</Date>
                <SignerName>Microsoft Windows Hardware Compatibility Publisher</SignerName>
              </Driver>
            </pnputil>
            """;

        var source = new TestablePnpUtilSource();
        var drivers = source.ParsePublic(xml);

        drivers.Should().HaveCount(1);
        drivers[0].InfName.Should().Be("oem3.inf");
        drivers[0].DriverVersion.Should().Be("12.1.2.3");
        drivers[0].DriverDate.Should().Be(new DateTime(2024, 2, 3));
    }

    [Fact]
    public void ParseOutput_XmlWithDtd_ReturnsEmpty()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE pnputil [ <!ENTITY expansion "x"> ]>
            <pnputil>
              <Driver DriverName="oem4.inf">
                <ProviderName>&expansion;</ProviderName>
              </Driver>
            </pnputil>
            """;

        var source = new TestablePnpUtilSource();
        source.ParsePublic(xml).Should().BeEmpty();
    }

    [Fact]
    public void ParseOutput_EmptyInput_ReturnsEmpty()
    {
        var source = new TestablePnpUtilSource();
        source.ParsePublic(string.Empty).Should().BeEmpty();
        source.ParsePublic("   ").Should().BeEmpty();
    }

    [Fact]
    public void ParseOutput_HeaderOnlyInput_ReturnsEmpty()
    {
        var source = new TestablePnpUtilSource();
        source.ParsePublic("Microsoft PnP Utility\n\n").Should().BeEmpty();
    }

    // PnpUtilDriverSource のパーサーを公開するテスト専用サブクラス
    private sealed class TestablePnpUtilSource : PnpUtilDriverSource
    {
        public TestablePnpUtilSource()
            : base(NullLogger<PnpUtilDriverSource>.Instance) { }

        public IReadOnlyList<AeroDriver.Core.Models.DriverInfo> ParsePublic(string output)
            => ParseEnumOutputPublic(output);
    }
}
