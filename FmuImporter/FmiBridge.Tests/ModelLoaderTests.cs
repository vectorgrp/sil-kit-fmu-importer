// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using System.IO.Compression;
using System.Text;
using Fmi;
using Fmi.FmiModel;

namespace FmiBridge.Tests;

[TestFixture]
public class ModelLoaderTests
{
  // xs:list attributes separated by arbitrary whitespace: multi-line array start value,
  // leading/trailing whitespace, tabs, multiple spaces and an empty list
  private const string Fmi3ModelDescriptionXml = """
    <?xml version="1.0" encoding="UTF-8"?>
    <fmiModelDescription fmiVersion="3.0" modelName="ListTest" instantiationToken="{00000000-0000-0000-0000-000000000000}">
      <CoSimulation modelIdentifier="ListTest" hasEventMode="true"/>
      <ModelVariables>
        <Float64 name="time" valueReference="0" causality="independent" variability="continuous"/>
        <UInt64 name="rows" valueReference="1" causality="structuralParameter" variability="tunable" start="3"/>
        <UInt64 name="cols" valueReference="2" causality="structuralParameter" variability="tunable" start="2"/>
        <Float64 name="matrix" valueReference="3" causality="parameter" variability="tunable" start="0.0 1.0
                                                                                                       2.0 3.0
                                                                                                       4.0 5.0">
          <Dimension valueReference="1"/>
          <Dimension valueReference="2"/>
        </Float64>
        <Int32 name="padded" valueReference="4" causality="parameter" variability="tunable" start="  1	 2  3  ">
          <Dimension start="3"/>
        </Int32>
        <Float64 name="out" valueReference="5" causality="output" variability="discrete" clocks=" 6 "/>
        <Clock name="clk" valueReference="6" causality="input" variability="discrete" intervalVariability="triggered"/>
        <Float64 name="out2" valueReference="7" causality="output" variability="discrete"/>
      </ModelVariables>
      <ModelStructure>
        <Output valueReference="5" dependencies="3
                                                 4" dependenciesKind="  fixed   fixed "/>
        <Output valueReference="7" dependencies="" dependenciesKind=""/>
      </ModelStructure>
    </fmiModelDescription>
    """;

  private string _tempDirectory = null!;

  [SetUp]
  public void Setup()
  {
    _tempDirectory = Path.Combine(Path.GetTempPath(), "FmiBridgeTests_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(_tempDirectory);
  }

  [TearDown]
  public void TearDown()
  {
    if (Directory.Exists(_tempDirectory))
    {
      Directory.Delete(_tempDirectory, recursive: true);
    }
  }

  private static string ModelDescriptionXml(string fmiVersion)
  {
    return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<fmiModelDescription fmiVersion=\"{fmiVersion}\" modelName=\"Test\"/>\n";
  }

  private string CreateFmu(string fmiVersion)
  {
    var fmuPath = Path.Combine(_tempDirectory, "test.fmu");
    using var zip = ZipFile.Open(fmuPath, ZipArchiveMode.Create);
    var entry = zip.CreateEntry("modelDescription.xml");
    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
    writer.Write(ModelDescriptionXml(fmiVersion));
    return fmuPath;
  }

  [TestCase("2.0", FmiVersions.Fmi2)]
  [TestCase("3.0", FmiVersions.Fmi3)]
  [TestCase("1.0", FmiVersions.Invalid)]
  public void FindFmiVersion_FmuPath_ReturnsVersionAndReleasesFile(string versionString, FmiVersions expected)
  {
    var fmuPath = CreateFmu(versionString);

    Assert.That(ModelLoader.FindFmiVersion(fmuPath), Is.EqualTo(expected));

    // The archive must be disposed: on Windows a leaked handle would prevent deleting the file
    Assert.That(() => File.Delete(fmuPath), Throws.Nothing);
  }

  [Test]
  public void FindFmiVersion_XmlPath_ReturnsVersionAndReleasesFile()
  {
    var xmlPath = Path.Combine(_tempDirectory, "modelDescription.xml");
    File.WriteAllText(xmlPath, ModelDescriptionXml("3.0"));

    Assert.That(ModelLoader.FindFmiVersion(xmlPath), Is.EqualTo(FmiVersions.Fmi3));
    Assert.That(() => File.Delete(xmlPath), Throws.Nothing);
  }

  [Test]
  public void FindFmiVersion_OpenArchive_DoesNotDisposeArchive()
  {
    var fmuPath = CreateFmu("2.0");

    using (var zip = ZipFile.OpenRead(fmuPath))
    {
      Assert.That(ModelLoader.FindFmiVersion(zip), Is.EqualTo(FmiVersions.Fmi2));
      // The archive is still usable by the caller after the version lookup
      Assert.That(ModelLoader.FindFmiVersion(zip), Is.EqualTo(FmiVersions.Fmi2));
    }

    Assert.That(() => File.Delete(fmuPath), Throws.Nothing);
  }

  [Test]
  public void FindFmiVersion_ArchiveWithoutModelDescription_Throws()
  {
    var fmuPath = Path.Combine(_tempDirectory, "empty.fmu");
    using (ZipFile.Open(fmuPath, ZipArchiveMode.Create))
    {
    }

    Assert.That(() => ModelLoader.FindFmiVersion(fmuPath), Throws.InstanceOf<NullReferenceException>());
    Assert.That(() => File.Delete(fmuPath), Throws.Nothing);
  }

  [Test]
  public void FindFmiVersion_Stream_DoesNotDisposeStream()
  {
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ModelDescriptionXml("3.0")));

    Assert.That(ModelLoader.FindFmiVersion(stream), Is.EqualTo(FmiVersions.Fmi3));
    Assert.That(stream.CanRead, Is.True);
  }

  private string CreateFmuFromModelDesc(string modelDescriptionXml)
  {
    var fmuPath = Path.Combine(_tempDirectory, "ListTest.fmu");
    using var zip = ZipFile.Open(fmuPath, ZipArchiveMode.Create);
    using var writer = new StreamWriter(zip.CreateEntry("modelDescription.xml").Open());
    writer.Write(modelDescriptionXml);
    return fmuPath;
  }

  private static void IgnoreLog(LogSeverity severity, string message)
  {
  }

  [Test]
  public void LoadModelFromFmu_ListAttributesWithArbitraryWhitespace_AreParsed()
  {
    var fmuPath = CreateFmuFromModelDesc(Fmi3ModelDescriptionXml);

    var modelDescription = ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog);

    Assert.That(modelDescription.Variables[3].Start, Is.EqualTo(new object[] { 0.0, 1.0, 2.0, 3.0, 4.0, 5.0 }));
    Assert.That(modelDescription.Variables[4].Start, Is.EqualTo(new object[] { 1, 2, 3 }));
    Assert.That(modelDescription.Variables[5].Clocks, Is.EqualTo(new uint[] { 6 }));
  }

  [Test]
  public void LoadModelFromFmu_InvalidValue_ReportsOriginalLine()
  {
    var invalidXml = Fmi3ModelDescriptionXml.Replace("4.0 5.0\"", "4.0 x\"");
    var fmuPath = CreateFmuFromModelDesc(invalidXml);

    var ex = Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));

    // the start attribute of "matrix" begins in line 8
    Assert.That(ex!.Message, Does.Contain("(8,"));
  }

  [Test]
  public void LoadModelFromFmu_EmptyScalarDimensionStart_IsRejected()
  {
    // Dimension@start is a scalar, not a list: an empty value must not be dropped like an empty list
    var invalidXml = Fmi3ModelDescriptionXml.Replace("<Dimension start=\"3\"/>", "<Dimension start=\"\"/>");
    var fmuPath = CreateFmuFromModelDesc(invalidXml);

    Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));
  }

  [TestCase("")]
  [TestCase("   ")]
  public void LoadModelFromFmu_EmptyScalarVariableStart_IsRejected(string start)
  {
    // an empty start is not dropped like an empty dependency list: a scalar variable needs exactly one value
    var invalidXml = Fmi3ModelDescriptionXml.Replace(
      "causality=\"structuralParameter\" variability=\"tunable\" start=\"3\"",
      $"causality=\"structuralParameter\" variability=\"tunable\" start=\"{start}\"");
    var fmuPath = CreateFmuFromModelDesc(invalidXml);

    Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));
  }

  [Test]
  public void LoadModelFromFmu_NonXmlWhitespaceInList_IsRejected()
  {
    // U+00A0 (no-break space) is not an xs:list separator: "1<U+00A0>2" must not be read as two values
    var invalidXml = Fmi3ModelDescriptionXml.Replace("start=\"  1\t 2  3  \"", $"start=\"1{(char)0xA0}2 3\"");
    var fmuPath = CreateFmuFromModelDesc(invalidXml);

    var ex = Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));

    // the start attribute of "padded" is in line 14
    Assert.That(ex!.Message, Does.Contain("(14,"));
  }
}
