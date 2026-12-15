// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using Fmi.FmiModel.Internal;
using Fmi3;

namespace Fmi.FmiModel;

public class ModelLoader
{
  internal static string GenerateHashString(string fmuPath)
  {
    using var sha256 = SHA256.Create();
    using var stream = File.OpenRead(fmuPath);
    var hashBytes = sha256.ComputeHash(stream);
    return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
  }

  internal static void SpawnFmuHashFile(string fmuPath, string outputDirectory)
  {
    var filePath = Path.Combine(outputDirectory, "fmu_SHA256.txt");
    File.WriteAllText(filePath, GenerateHashString(fmuPath));
  }

  private static string GetTargetFolderPath(string fmuPath)
  {
    return Path.Combine(Path.GetDirectoryName(fmuPath)!, Path.GetFileNameWithoutExtension(fmuPath));
  }

  private static void ExtractFmuToDirectory(string fmuPath, string destinationPath)
  {
    Directory.CreateDirectory(destinationPath);
    ZipFile.ExtractToDirectory(fmuPath, destinationPath);
  }

  internal static bool ShaComparisonIsOk(string fmuPath)
  {
    var fmuDirectory = Path.Combine(Path.GetDirectoryName(fmuPath)!, Path.GetFileNameWithoutExtension(fmuPath));
    var hashFilePath = Path.Combine(fmuDirectory, "fmu_SHA256.txt");

    if (!File.Exists(hashFilePath))
    {
      return false;
    }

    var existingHash = File.ReadAllText(hashFilePath).Trim();
    var currentHash = GenerateHashString(fmuPath);

    return string.Equals(existingHash, currentHash, StringComparison.OrdinalIgnoreCase);
  }

  public static void CreatePersistentFmuArtifacts(string fmuPath)
  {
    var targetFolderPath = GetTargetFolderPath(fmuPath);

    if (Directory.Exists(targetFolderPath))
    {
      Console.WriteLine($"An extracted FMU already exists at [{targetFolderPath}], overwriting the directory with the new FMU.");
      Directory.Delete(targetFolderPath, recursive: true);
    }

    ExtractFmuToDirectory(fmuPath, targetFolderPath);
    SpawnFmuHashFile(fmuPath, targetFolderPath);

    Console.WriteLine($"Extracted FMU to the following persistent directory [{targetFolderPath}]");
  }

  internal static void ExtractFmu(string fmuPath, bool usePersistedFmu, out string extractedPath, out bool isTemporary, Action<LogSeverity, string> logCallback)
  {
    var targetFolderPath = GetTargetFolderPath(fmuPath);
    bool folderExists = Directory.Exists(targetFolderPath) && Directory.EnumerateFileSystemEntries(targetFolderPath).Any();

    if(usePersistedFmu)
    {
      if(folderExists) 
      {
        isTemporary = false;
        extractedPath = targetFolderPath;
        if (ShaComparisonIsOk(fmuPath))
        {
          logCallback.Invoke(LogSeverity.Debug, $"Persistence SHA256 check passed.");
          return;
        }
        else
        {
          throw new InvalidOperationException(
          $"Persistence SHA256 check failed: hash of FMU at '{fmuPath}' does not match the hash in '{targetFolderPath}'.\n" +
          $"Persistent artifacts may be outdated or invalid. Please regenerate them by running:\n" +
          $"FmuImporter(.exe) -f {fmuPath} --persist");
        }
      }
      else 
      {
        throw new InvalidOperationException(
          $"Persistence use requested, but no persistent FMU found at '{targetFolderPath}'.\n" +
          $"Please generate it by running: FmuImporter(.exe) -f {fmuPath} --persist\")");
      }
    }

    var tempDirectory = CreateTempDirectory();
    var tempTargetPath = Path.Combine(tempDirectory, Path.GetFileNameWithoutExtension(fmuPath));

    ExtractFmuToDirectory(fmuPath, tempTargetPath);

    extractedPath = tempTargetPath;
    isTemporary = true;
  }

  private static string CreateTempDirectory()
  {
    var tempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    if (File.Exists(tempDirectory))
    {
      // try again
      return CreateTempDirectory();
    }
    else
    {
      Directory.CreateDirectory(tempDirectory);
      return tempDirectory;
    }
  }

  // Attributes of type xs:list in the FMI 2.0 schema (collection-backed in the generated classes)
  private static readonly HashSet<string> Fmi2ListAttributes = new() { "dependencies", "dependenciesKind" };

  // Attributes of type xs:list in the FMI 3.0 schema (collection-backed in the generated classes)
  private static readonly HashSet<string> Fmi3ListAttributes =
    new() { "start", "clocks", "dependencies", "dependenciesKind" };

  // Dimension at start is a scalar (xs:unsignedLong), not a list: leave it to the deserializer, which rejects empty values
  private static bool IsScalarDimensionStart(XAttribute attribute)
  {
    return attribute.Name.LocalName == "start" && attribute.Parent?.Name.LocalName == "Dimension";
  }

  // XML Schema whitespace (xs:list separators); other Unicode whitespace such as U+00A0 is not a separator
  private static readonly char[] XmlWhitespace = { ' ', '\t', '\r', '\n' };

  // Parses the model description once; XmlSerializer then reads the normalized in-memory tree.
  private static XDocument ParseAndNormalizeModelDescription(string xml, FmiVersions fmiVersion)
  {
    var listAttributes = fmiVersion == FmiVersions.Fmi2 ? Fmi2ListAttributes : Fmi3ListAttributes;

    // XmlSerializer splits xs:list attributes on every single whitespace character and fails on the resulting
    // empty items. List items are separated by any amount of XML whitespace.
    var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
    foreach (var attribute in doc.Descendants().Attributes().ToList())
    {
      if (attribute.Name.Namespace != XNamespace.None || !listAttributes.Contains(attribute.Name.LocalName) ||
          IsScalarDimensionStart(attribute))
      {
        continue;
      }

      var items = attribute.Value.Split(XmlWhitespace, StringSplitOptions.RemoveEmptyEntries);
      if (items.Length == 0)
      {
        // Empty dependency and clock lists are valid; an empty start is left to the deserializer, which rejects it
        if (attribute.Name.LocalName != "start")
        {
          attribute.Remove();
        }

        continue;
      }

      var collapsed = string.Join(' ', items);
      if (collapsed != attribute.Value)
      {
        attribute.Value = collapsed;
      }

      // XmlSerializer splits on any Unicode whitespace: an item containing non-XML whitespace (e.g. U+00A0)
      // would be split into several valid values instead of being rejected
      if (items.Any(item => item.Any(char.IsWhiteSpace)))
      {
        throw new InvalidOperationException(
          $"Invalid list value '{attribute.Value}' in attribute '{attribute.Name.LocalName}' at " +
          $"({((IXmlLineInfo)attribute).LineNumber}, {((IXmlLineInfo)attribute).LinePosition}): " +
          "list items must be separated by XML whitespace (space, tab, carriage return, line feed).");
      }
    }

    return doc;
  }

  internal static ModelDescription LoadModelFromExtractedPath(
    string extractedFmuPath, Action<LogSeverity, string> logCallback)
  {
    var modelDescriptionPath = $"{extractedFmuPath}/modelDescription.xml";
    if (!File.Exists(modelDescriptionPath))
    {
      throw new FileNotFoundException("ModelDescription.xml is missing.");
    }

    return LoadModelFromXml(
      File.ReadAllText(modelDescriptionPath),
      FindFmiVersion(modelDescriptionPath),
      logCallback);
  }

  // Reads the model description directly from the FMU archive.
  // The FMU is neither extracted nor is its binary loaded, so this works for FMUs built for any platform.
  public static ModelDescription LoadModelFromFmu(string fmuPath, Action<LogSeverity, string> logCallback)
  {
    using var zip = ZipFile.OpenRead(fmuPath);
    return LoadModelFromFmu(zip, logCallback);
  }

  // Reads the model description from an FMU archive that is already open.
  // The caller keeps ownership of the archive and is responsible for disposing it.
  public static ModelDescription LoadModelFromFmu(ZipArchive fmuArchive, Action<LogSeverity, string> logCallback)
  {
    var zipEntry = fmuArchive.GetEntry("modelDescription.xml");
    if (zipEntry == null)
    {
      throw new FileNotFoundException("ModelDescription.xml is missing.");
    }

    string modelDescriptionXml;
    using (var reader = new StreamReader(zipEntry.Open()))
    {
      modelDescriptionXml = reader.ReadToEnd();
    }

    FmiVersions fmiVersion;
    using (var stringReader = new StringReader(modelDescriptionXml))
    {
      fmiVersion = FindFmiVersion(stringReader);
    }

    return LoadModelFromXml(modelDescriptionXml, fmiVersion, logCallback);
  }

  private static ModelDescription LoadModelFromXml(
    string modelDescriptionXml, FmiVersions fmiVersion, Action<LogSeverity, string> logCallback)
  {
    ModelDescription? commonDescription = null;

    switch (fmiVersion)
    {
      case FmiVersions.Fmi2:
      {
        var doc = ParseAndNormalizeModelDescription(modelDescriptionXml, fmiVersion);
        using var xmlReader = doc.CreateReader();
        var ser = new XmlSerializer(typeof(Fmi2.fmiModelDescription));
        var fmiModelDescription = ser.Deserialize(xmlReader) as Fmi2.fmiModelDescription;
        if (fmiModelDescription != null)
        {
          commonDescription = new ModelDescription(fmiModelDescription, logCallback);
        }

        break;
      }
      case FmiVersions.Fmi3:
      {
        var doc = ParseAndNormalizeModelDescription(modelDescriptionXml, fmiVersion);
        using var xmlReader = doc.CreateReader();
        var ser = new XmlSerializer(typeof(fmiModelDescription));
        var fmiModelDescription = ser.Deserialize(xmlReader) as Fmi3.fmiModelDescription;
        if (fmiModelDescription != null)
        {
          commonDescription = new ModelDescription(fmiModelDescription, logCallback);
        }
        break;
      }
      default:
        throw new NotSupportedException();
    }

    if (commonDescription == null)
    {
      throw new NullReferenceException("Failed to initialize model description object.");
    }

    return commonDescription;
  }


  internal static TerminalsAndIcons? LoadTerminalsAndIconsFromExtractedPath(
    string extractedFmuPath, ModelDescription modelDescription, Action<LogSeverity, string> logCallback)
  {
    var terminalsAndIconsPath = $"{extractedFmuPath}/{TerminalsAndIconsEntryPath}";
    if (!File.Exists(terminalsAndIconsPath))
    {
      return null;
    }

    using var fileStreamTerminals = File.Open(terminalsAndIconsPath, FileMode.Open);
    return LoadTerminalsAndIconsFromStream(fileStreamTerminals, modelDescription, logCallback);
  }

  // Reads the terminals and icons directly from the FMU archive (if it contains any).
  // The FMU is neither extracted nor is its binary loaded, so this works for FMUs built for any platform.
  public static TerminalsAndIcons? LoadTerminalsAndIconsFromFmu(
    string fmuPath, ModelDescription modelDescription, Action<LogSeverity, string> logCallback)
  {
    using var zip = ZipFile.OpenRead(fmuPath);
    return LoadTerminalsAndIconsFromFmu(zip, modelDescription, logCallback);
  }

  // Reads the terminals and icons (if any) from an FMU archive that is already open.
  // The caller keeps ownership of the archive and is responsible for disposing it.
  public static TerminalsAndIcons? LoadTerminalsAndIconsFromFmu(
    ZipArchive fmuArchive, ModelDescription modelDescription, Action<LogSeverity, string> logCallback)
  {
    var zipEntry = fmuArchive.GetEntry(TerminalsAndIconsEntryPath);
    if (zipEntry == null)
    {
      return null;
    }

    using var stream = zipEntry.Open();
    return LoadTerminalsAndIconsFromStream(stream, modelDescription, logCallback);
  }

  private const string TerminalsAndIconsEntryPath = "terminalsAndIcons/terminalsAndIcons.xml";

  private static TerminalsAndIcons LoadTerminalsAndIconsFromStream(
    Stream stream, ModelDescription modelDescription, Action<LogSeverity, string> logCallback)
  {
    var serTerminals = new XmlSerializer(typeof(fmiTerminalsAndIcons));
    if (serTerminals.Deserialize(stream) is not fmiTerminalsAndIcons terminalsAndIcons)
    {
      throw new NullReferenceException("Failed to initialize terminal and icons object.");
    }

    return new TerminalsAndIcons(terminalsAndIcons, modelDescription, logCallback);
  }

  // Accepts either the path to a modelDescription.xml file or the path to an FMU archive
  public static FmiVersions FindFmiVersion(string fmuPath)
  {
    if (Path.GetExtension(fmuPath) == ".xml")
    {
      using var fileStream = File.OpenRead(fmuPath);
      return FindFmiVersion(fileStream);
    }

    using var zip = ZipFile.OpenRead(fmuPath);
    return FindFmiVersion(zip);
  }

  // Reads the FMI version from an FMU archive that is already open.
  // The caller keeps ownership of the archive and is responsible for disposing it.
  public static FmiVersions FindFmiVersion(ZipArchive fmuArchive)
  {
    var zipEntry = fmuArchive.GetEntry("modelDescription.xml");
    if (zipEntry == null)
    {
      throw new NullReferenceException("FMU does not have a model description.");
    }

    using var entryStream = zipEntry.Open();
    return FindFmiVersion(entryStream);
  }

  // Reads the FMI version from a stream containing a model description XML.
  // The stream is not disposed.
  public static FmiVersions FindFmiVersion(Stream modelDescriptionStream)
  {
    var doc = new XmlDocument();
    doc.Load(modelDescriptionStream);
    return ParseFmiVersion(doc);
  }

  private static FmiVersions FindFmiVersion(TextReader modelDescriptionReader)
  {
    var doc = new XmlDocument();
    doc.Load(modelDescriptionReader);
    return ParseFmiVersion(doc);
  }

  private static FmiVersions ParseFmiVersion(XmlDocument modelDescriptionDocument)
  {
    var root = modelDescriptionDocument.DocumentElement;
    var node = root?.SelectSingleNode("//fmiModelDescription");
    var attr = node?.Attributes?.GetNamedItem("fmiVersion");

    switch (attr?.Value)
    {
      case "2.0":
        return FmiVersions.Fmi2;
      case "3.0":
        return FmiVersions.Fmi3;
      default:
        return FmiVersions.Invalid;
    }
  }

  private static bool IsLayeredStandardBus(in TerminalsAndIcons? terminalsAndIcons)
  {
    return (terminalsAndIcons != null) && terminalsAndIcons.Terminals.Values.Any(terminal => terminal.TerminalKind == "org.fmi-ls-bus.network-terminal");
  }

  public static void CheckCoSimAttributes(in ModelDescription modelDescription, in TerminalsAndIcons? TerminalsAndIcons, Action<LogSeverity, string> logCallback)
  {
    var coSimulation = modelDescription.CoSimulation;
    // Check general CoSimulation attributes' requirements
    if(coSimulation.ProvidesIntermediateUpdate)
    {
      logCallback.Invoke(LogSeverity.Warning, "[providesIntermediateUpdate=true] has been loaded as a Co-Simulation attribute but the FMU Importer expects it to be [providesIntermediateUpdate=false].");
    }

    if (coSimulation.MightReturnEarlyFromDoStep)
    {
      logCallback.Invoke(LogSeverity.Warning, "[mightReturnEarlyFromDoStep=true] has been loaded as a Co-Simulation attribute but the FMU Importer expects it to be [mightReturnEarlyFromDoStep=false].");
    }

    if (coSimulation.CanReturnEarlyAfterIntermediateUpdate)
    {
      logCallback.Invoke(LogSeverity.Warning, "[canReturnEarlyAfterIntermediateUpdate=true] has been loaded as a Co-Simulation attribute but the FMU Importer expects it to be [canReturnEarlyAfterIntermediateUpdate=false].");
    }

    // Check FLI-LS-BUS specific attributes' requirements
    if (IsLayeredStandardBus(in TerminalsAndIcons) && !coSimulation.hasEventMode)
    {
      logCallback.Invoke(LogSeverity.Warning, "[hasEventMode=false] has been loaded as a Co-Simulation attribute but the FMU Importer expects it to be [hasEventMode=true] for FMI-LS-BUS compatibility.");
    }

    // Special case of the FixedInternalStepSize that defaults to 1ms if not set in modelDescription.xml
    if (modelDescription.FmiVersion == FmiVersions.Fmi3.ToString())
    {
      if (coSimulation.FixedInternalStepSize == null)
      {
        logCallback.Invoke(LogSeverity.Warning, "The Model Description lacks the Co-Simulation attribute [fixedInternalStepSize]. The FMU Importer will internally default it to 1[ms].");
      }
    }
  }
}

