// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using System.IO.Compression;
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
    _tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(_tempDirectory);
  }

  [TearDown]
  public void TearDown()
  {
    Directory.Delete(_tempDirectory, recursive: true);
  }

  private string CreateFmu(string modelDescriptionXml)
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
    var fmuPath = CreateFmu(Fmi3ModelDescriptionXml);

    var modelDescription = ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog);

    Assert.That(modelDescription.Variables[3].Start, Is.EqualTo(new object[] { 0.0, 1.0, 2.0, 3.0, 4.0, 5.0 }));
    Assert.That(modelDescription.Variables[4].Start, Is.EqualTo(new object[] { 1, 2, 3 }));
    Assert.That(modelDescription.Variables[5].Clocks, Is.EqualTo(new uint[] { 6 }));
  }

  [Test]
  public void LoadModelFromFmu_InvalidValue_ReportsOriginalLine()
  {
    var invalidXml = Fmi3ModelDescriptionXml.Replace("4.0 5.0\"", "4.0 x\"");
    var fmuPath = CreateFmu(invalidXml);

    var ex = Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));

    // the start attribute of "matrix" begins in line 8
    Assert.That(ex!.Message, Does.Contain("(8,"));
  }

  [Test]
  public void LoadModelFromFmu_EmptyScalarDimensionStart_IsRejected()
  {
    // Dimension@start is a scalar, not a list: an empty value must not be dropped like an empty list
    var invalidXml = Fmi3ModelDescriptionXml.Replace("<Dimension start=\"3\"/>", "<Dimension start=\"\"/>");
    var fmuPath = CreateFmu(invalidXml);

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
    var fmuPath = CreateFmu(invalidXml);

    Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));
  }

  [Test]
  public void LoadModelFromFmu_NonXmlWhitespaceInList_IsRejected()
  {
    // U+00A0 (no-break space) is not an xs:list separator: "1<U+00A0>2" must not be read as two values
    var invalidXml = Fmi3ModelDescriptionXml.Replace("start=\"  1\t 2  3  \"", $"start=\"1{(char)0xA0}2 3\"");
    var fmuPath = CreateFmu(invalidXml);

    var ex = Assert.Throws<InvalidOperationException>(() => ModelLoader.LoadModelFromFmu(fmuPath, IgnoreLog));

    // the start attribute of "padded" is in line 14
    Assert.That(ex!.Message, Does.Contain("(14,"));
  }
}
