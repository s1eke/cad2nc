using System.Globalization;
using Cad2Nc.Application;
using Cad2Nc.Core;

namespace Cad2Nc.Tests.ViewModels;

public sealed class ParameterCatalogTests
{
    [Fact]
    public void CatalogDefinesUniqueKeysAndExactPortableParameterCount()
    {
        var allKeys = ParameterCatalog.All.Select(d => d.Key).ToArray();
        Assert.Equal(allKeys.Length, allKeys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(30, ParameterCatalog.PortableParameters.Length);
        Assert.All(ParameterCatalog.All, descriptor =>
        {
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Key));
            Assert.False(string.IsNullOrWhiteSpace(descriptor.Label));
            Assert.False(string.IsNullOrWhiteSpace(descriptor.InspectionGroupId));
            Assert.StartsWith("review.", descriptor.InspectionGroupId, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void JsonFieldListsMatchPortableSections()
    {
        Assert.Equal<string>(["toolNumber", "lengthOffset", "toolType", "diameter", "spindleDirection"],
            ParameterCatalog.ToolJsonFields);
        Assert.Equal(16, ParameterCatalog.MachiningJsonFields.Length);
        Assert.Contains("prioritizePartStability", ParameterCatalog.MachiningJsonFields);
        Assert.Contains("leaveSkin", ParameterCatalog.MachiningJsonFields);
        Assert.Equal<string>(["profile", "toolChange", "useProgramEnvelope", "parkAtEnd", "parkX", "parkY", "parkZ", "emitM17"],
            ParameterCatalog.MachineJsonFields);
    }

    [Fact]
    public void SimpleCoreAndAdvancedRecoveryClassificationMatchesDesign()
    {
        string[] expectedSimpleCore =
        [
            nameof(MachineConfig.Profile),
            nameof(MachiningConfig.BoardThickness),
            nameof(MachiningConfig.CuttingDepth),
            nameof(MachiningConfig.LeaveSkin),
            nameof(ToolConfig.Diameter)
        ];

        foreach (var field in expectedSimpleCore)
        {
            Assert.True(ParameterCatalog.IsSimpleCoreField(field));
            Assert.False(ParameterCatalog.RequiresAdvancedRecoveryField(field));
        }

        Assert.False(ParameterCatalog.IsSimpleCoreField(nameof(MachiningConfig.PrioritizePartStability)));
        Assert.False(ParameterCatalog.RequiresAdvancedRecoveryField(nameof(MachiningConfig.PrioritizePartStability)));

        foreach (var advancedField in new[]
        {
            nameof(MachiningConfig.SafeZ),
            nameof(ToolConfig.ToolNumber),
            nameof(MachineConfig.ParkZ),
            nameof(WorkpieceSetup.SheetContourId),
            nameof(WorkpieceSetup.ManualOrigin),
            "CutSide",
            "Contours"
        })
        {
            Assert.False(ParameterCatalog.IsSimpleCoreField(advancedField));
            Assert.True(ParameterCatalog.RequiresAdvancedRecoveryField(advancedField));
        }
    }

    [Fact]
    public void TaskLocalAndInspectionGroupMappingsAreConsistent()
    {
        Assert.True(ParameterCatalog.IsTaskLocalField(nameof(WorkpieceSetup.SheetContourId)));
        Assert.True(ParameterCatalog.IsTaskLocalField(nameof(WorkpieceSetup.ManualOrigin)));
        Assert.True(ParameterCatalog.IsTaskLocalField("ManualOriginX"));
        Assert.True(ParameterCatalog.IsTaskLocalField("ManualOriginY"));
        Assert.False(ParameterCatalog.IsTaskLocalField(nameof(ToolConfig.Diameter)));

        Assert.Equal(ParameterCatalog.ReviewSelectionGroup, ParameterCatalog.GetInspectionGroupId("Contours"));
        Assert.Equal(ParameterCatalog.ReviewSelectionGroup, ParameterCatalog.GetInspectionGroupId("CutSide"));
        Assert.Equal(ParameterCatalog.ReviewToolGroup, ParameterCatalog.GetInspectionGroupId(nameof(ToolConfig.Diameter)));
        Assert.Equal(ParameterCatalog.ReviewDepthGroup, ParameterCatalog.GetInspectionGroupId(nameof(MachiningConfig.CuttingDepth)));
        Assert.Equal(ParameterCatalog.ReviewControllerGroup, ParameterCatalog.GetInspectionGroupId(nameof(MachineConfig.ParkZ)));
        Assert.Equal(ParameterCatalog.ReviewOriginGroup, ParameterCatalog.GetInspectionGroupId(nameof(WorkpieceSetup.SheetContourId)));
        Assert.Equal(ParameterCatalog.ReviewOriginGroup, ParameterCatalog.GetInspectionGroupId("UnknownField"));
    }

    [Fact]
    public void CompareFormatsEnumsBooleansAndUnitsConsistently()
    {
        var current = ConfigurationDefaults.Lnc();
        var candidate = ConfigurationDefaults.Legacy();

        var rows = ParameterCatalog.Compare(current, candidate);
        Assert.Equal(30, rows.Count);
        Assert.Equal(rows, ParameterConfigurationStorage.Compare(current, candidate));
        Assert.Contains(rows, r => r.Key == nameof(MachineConfig.Profile) && r.IsChanged &&
            r.CurrentValue.Contains("宝元") && r.ImportedValue.Contains("Fanuc"));
        Assert.Contains(rows, r => r.Key == nameof(MachiningConfig.LayeredCutting) && r.IsChanged &&
            r.CurrentValue == "关闭" && r.ImportedValue == "开启");
        Assert.Contains(rows, r => r.Key == nameof(ToolConfig.Diameter) && r.CurrentValue.EndsWith(" mm", StringComparison.Ordinal));
    }

    [Fact]
    public void ApplicationNumberInputNormalizerSupportsCommaLocaleWithDecimalDotFallback()
    {
        var german = CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal(18.5, Cad2Nc.Application.NumberInputNormalizer.ParseText("18,5", german));
        Assert.Equal(18.5, Cad2Nc.Application.NumberInputNormalizer.ParseText("18.5", german));
        Assert.Equal(-0.1, Cad2Nc.Application.NumberInputNormalizer.ParseText("-0.1", german));
        Assert.True(double.IsNaN(Cad2Nc.Application.NumberInputNormalizer.ParseText("   ", german)));
        Assert.True(double.IsNaN(Cad2Nc.Application.NumberInputNormalizer.ParseText("abc", german)));

        Assert.Equal(0.5, Cad2Nc.Application.NumberInputNormalizer.Normalize(nameof(MachiningConfig.LeaveSkin), 0.46));
        Assert.Equal(0.0, Cad2Nc.Application.NumberInputNormalizer.Normalize(nameof(MachiningConfig.LeaveSkin), -0.3));
        Assert.Equal(12.345, Cad2Nc.Application.NumberInputNormalizer.Normalize(nameof(ToolConfig.Diameter), 12.345));

        Assert.Equal(0, Cad2Nc.Application.NumberInputNormalizer.CountCodeLines(""));
        Assert.Equal(3, Cad2Nc.Application.NumberInputNormalizer.CountCodeLines("G54\r\nT2\r\nM30"));
        Assert.Equal("0", Cad2Nc.Application.NumberInputNormalizer.FormatGridLabel(-0.0001));
        Assert.Equal("12.5", Cad2Nc.Application.NumberInputNormalizer.FormatGridLabel(12.5));
    }
}
