// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using Fmi;
using Fmi.Binding;
using Fmi.FmiModel.Internal;
using FmuImporter.Config;
using FmuImporter.Fmu;
using FmuImporter.Models.CommDescription;
using FmuImporter.Models.Config;
using FmuImporter.Models.Exceptions;
using FmuImporter.SilKit;
using SilKit;
using SilKit.Services.Can;
using SilKit.Services.Ethernet;
using SilKit.Services.Lin;
using SilKit.Services.Logger;
using SilKit.Services.Orchestration;
using SilKit.Services.Rpc;
using System.Data;
using System.Diagnostics;

namespace FmuImporter;

public class FmuImporter
{
  private enum SilKitStatus
  {
    Uninitialized,
    Initialized, // Connected & Logger available
    LifecycleStarted,
    Stopped,
    ShutDown
  }

  private SilKitStatus CurrentSilKitStatus { get; set; } = SilKitStatus.Uninitialized;

  private SilKitEntity SilKitEntity { get; }
  private SilKitDataManager SilKitDataManager { get; }
  private SilKitCanManager SilKitCanManager { get; }
  private SilKitEthernetManager SilKitEthernetManager { get; }
  private SilKitLinManager SilKitLinManager { get; }
  private SilKitRpcClientManager SilKitRpcClientManager { get; set; }
  private SilKitRpcServerManager SilKitRpcServerManager { get; set; }
  private FmuEntity FmuEntity { get; }
  private FmuDataManager FmuDataManager { get; set; }
  private FmuCanManager FmuCanManager { get; set; }
  private FmuEthernetManager FmuEthernetManager { get; set; }
  private FmuLinManager FmuLinManager { get; set; }
  private FmuRpcManager FmuRpcClientManager { get; set; }
  private FmuRpcManager FmuRpcServerManager { get; set; }
  private Dictionary<uint /*vRef*/, bool /*isActive*/> InputTxClocks { get; } = new(); // Tx_Clocks for all FMI-LS-BUS

  private readonly Configuration _fmuImporterConfig = null!;
  private readonly CommunicationInterfaceInternal? _fmuImporterCommInterface;

  private readonly Dictionary<string, Parameter>? _configuredParameters;
  private readonly Dictionary<string, Parameter>? _configuredStructuralParameters;

  // Runs all FMU calls on one thread (some FMUs are thread-affine); null in legacy thread mode
  private readonly FmuExecutionThread? _fmuExecutionThread;

  // Set by RequestStop (e.g., Ctrl+C), which may be called from any thread
  private readonly object _stopRequestLock = new();
  private bool _stopRequested;

  public FmuImporter(
    string fmuPath,
    string silKitConfigurationPath,
    string? fmuImporterConfigFilePath,
    string? fmuImporterCommInterfaceFilePath,
    string participantName,
    LifecycleService.LifecycleConfiguration.Modes lifecycleMode,
    TimeSyncModes timeSyncMode,
    bool usePersistedFmu,
    bool useClockPubSubElements,
    bool legacyThreadMode,
    Func<bool>? isStopRequested = null)
  {
    AppDomain.CurrentDomain.UnhandledException +=
      (sender, e) =>
      {
        if (Environment.ExitCode == ExitCodes.Success)
        {
          Environment.ExitCode = ExitCodes.UnhandledException;
        }

        Console.ForegroundColor = ConsoleColor.Red;
        // Log unhandled exceptions
        if (e.ExceptionObject is Exception ex)
        {
          Console.WriteLine($"Unhandled exception: {ex.Message}.\nMore information was written to the debug console.");
          Debug.WriteLine($"Unhandled exception: {ex}.");
        }
        else
        {
          Console.WriteLine($"Unhandled non-exception object: {e.ExceptionObject}");
        }

        Console.ResetColor();
      };

    // Created before the FMU is loaded so that it is instantiated on this thread
    if (!legacyThreadMode)
    {
      _fmuExecutionThread = new FmuExecutionThread();
    }

    try
    {
      if (string.IsNullOrEmpty(fmuImporterConfigFilePath))
      {
        _fmuImporterConfig = new Configuration();
        _fmuImporterConfig.MergeIncludes();
      }
      else
      {
        _fmuImporterConfig = ConfigParser.LoadConfiguration(fmuImporterConfigFilePath);
        _fmuImporterConfig.MergeIncludes();
      }
    }
    catch (Exception e)
    {
      LogErrorToConsole(e);
      // the caller never gets an instance to dispose, so stop the FMU thread here
      _fmuExecutionThread?.Dispose();
      throw;
    }

    try
    {
      if (!string.IsNullOrEmpty(fmuImporterCommInterfaceFilePath))
      {
        _fmuImporterCommInterface =
          CommunicationInterfaceDescriptionParser.Load(fmuImporterCommInterfaceFilePath);
      }
    }
    catch (Exception e)
    {
      Console.WriteLine(e);
      _fmuExecutionThread?.Dispose();
      throw;
    }

    try
    {
      FmuEntity_OnFmuLogToConsole(LogSeverity.Information, $"Loading the FMU '{fmuPath}'.");

      // Load/instantiate the FMU on the dedicated FMU thread (if any) so that all subsequent
      // native FMU calls - instantiation, stepping and teardown - happen on that same thread.
      FmuEntity = RunOnFmuThread(() => new FmuEntity(fmuPath, usePersistedFmu, FmuEntity_OnFmuLogToConsole));

      _configuredParameters = _fmuImporterConfig.GetParameters();
      _configuredStructuralParameters = new Dictionary<string, Parameter>();

      if (_fmuImporterCommInterface is null)
      {
        if (FmuEntity.ModelDescription.VariableNamingConvention is ModelDescription.VariableNamingConventions
              .Structured ||
            _fmuImporterConfig?.AlwaysUseStructuredNamingConvention is true)
        {
          _fmuImporterCommInterface = CommunicationInterfaceDescriptionParser.Parse(
            new Fmi.Supplements.CommInterfaceGenerator(FmuEntity.Binding, useClockPubSubElements).CommInterfaceText);
        }
      }

      var myStructParams = FmuEntity.ModelDescription.Variables
                                    .Where(kvp => kvp.Value.Causality == Variable.Causalities.StructuralParameter)
                                    .Select(v => v.Value.Name);
      foreach (var myStructParam in myStructParams)
      {
        var success = _configuredParameters.Remove(myStructParam, out var param);
        if (!success)
        {
          continue;
        }

        _configuredStructuralParameters.Add(myStructParam, param!);
      }

      if (_fmuImporterConfig!.StopTime != null)
      {
        // overwrite the stop time in the model description, the simulation relies on this value to determine when to terminate
        FmuEntity.ModelDescription.DefaultExperiment.StopTime = _fmuImporterConfig.StopTime;
      }

      if (FmuEntity.ModelDescription.DefaultExperiment.StartTime != 0.0)
      {
        FmuEntity_OnFmuLogToConsole(
          LogSeverity.Warning,
          $"The startTime '{FmuEntity.ModelDescription.DefaultExperiment.StartTime}' of the FMU's DefaultExperiment " +
          $"is ignored. The FMU Importer starts the FMU at time 0 to keep the FMU time aligned with the SIL Kit time.");
        FmuEntity.ModelDescription.DefaultExperiment.StartTime = 0.0;
      }

      // Initialize FMU (on the dedicated FMU thread, if any)
      RunOnFmuThread(() => FmuEntity.PrepareFmu(FmuConfigurationAction, FmuInitializationAction));

      FmuEntity_OnFmuLogToConsole(LogSeverity.Information, $"The FMU '{Path.GetFileNameWithoutExtension(fmuPath)}' was loaded.");
    }
    catch (Exception e)
    {
      LogErrorToConsole(e);
      if (Environment.ExitCode == ExitCodes.Success)
      {
        Environment.ExitCode = ExitCodes.ErrorDuringInitialization;
      }

      ExitFmuImporter();
      _fmuExecutionThread?.Dispose();
      throw;
    }

    if (isStopRequested?.Invoke() == true)
    {
      // A stop was requested while the FMU was loading: do not join the SIL Kit simulation
      FmuEntity_OnFmuLogToConsole(LogSeverity.Information, "A stop was requested. The FMU Importer exits.");
      try
      {
        RunOnFmuThread(
          () =>
          {
            try
            {
              TerminateFmuIfInitialized();
            }
            finally
            {
              FmuEntity.Dispose();
            }
          });
      }
      finally
      {
        _fmuExecutionThread?.Dispose();
      }

      throw new StopRequestedException();
    }

    try
    {
      // The FMU is ready - join the SIL Kit simulation
      SilKitEntity = new SilKitEntity(
        silKitConfigurationPath,
        participantName,
        lifecycleMode,
        timeSyncMode,
        _fmuExecutionThread);

      // The SIL Kit logger is now available and used instead of the console
      FmuEntity.OnFmuLog -= FmuEntity_OnFmuLogToConsole;
      FmuEntity.OnFmuLog += FmuEntity_OnFmuLog;

      SilKitDataManager = new SilKitDataManager(SilKitEntity);
      CurrentSilKitStatus = SilKitStatus.Initialized;

      // Initialize FmuDataManager
      FmuDataManager = new FmuDataManager(FmuEntity.Binding, FmuEntity.ModelDescription, FmuEntity_OnFmuLog, useClockPubSubElements);
    }
    catch (Exception ex)
    {
      LogErrorToConsole(ex);
      if (Environment.ExitCode == ExitCodes.Success)
      {
        Environment.ExitCode = ExitCodes.ErrorDuringInitialization;
      }

      ExitFmuImporter();
      _fmuExecutionThread?.Dispose();
      throw;
    }

    try
    {
      // create a temporary copy to avoid modifying the FmuEntity's ModelDescription
      var modelDescriptionVariables = new Dictionary<uint, Variable>(FmuEntity.ModelDescription.Variables);

      if (FmuEntity.TerminalsAndIcons != null)
      {
        foreach (var pairNameTerminal in FmuEntity.TerminalsAndIcons.Terminals)
        {
          // handle CAN terminal if any
          if (pairNameTerminal.Value.InternalTerminalKind == InternalTerminalKind.CAN)
          {
            FmuCanManager ??= new FmuCanManager(FmuEntity.Binding, FmuEntity_OnFmuLog);
            SilKitCanManager ??= new SilKitCanManager(SilKitEntity);
          }
          else if (pairNameTerminal.Value.InternalTerminalKind == InternalTerminalKind.ETHERNET)
          {
            FmuEthernetManager ??= new FmuEthernetManager(FmuEntity.Binding, FmuEntity_OnFmuLog);
            SilKitEthernetManager ??= new SilKitEthernetManager(SilKitEntity);
          }
          else if (pairNameTerminal.Value.InternalTerminalKind == InternalTerminalKind.LIN)
          {
            FmuLinManager ??= new FmuLinManager(FmuEntity.Binding, FmuEntity_OnFmuLog);
            SilKitLinManager ??= new SilKitLinManager(SilKitEntity);
          }
          // handle RPC terminal if any
          else if (pairNameTerminal.Value.InternalTerminalKind == InternalTerminalKind.RPC_CLIENT)
          {
            FmuRpcClientManager ??= new FmuRpcManager(FmuEntity.Binding, FmuEntity_OnFmuLog);
            SilKitRpcClientManager ??= new SilKitRpcClientManager(SilKitEntity);

            var (vRef_RxId, vRef_RxArgs) = pairNameTerminal.Value.GetRpcValueRefsByIdArgs("Rx_ReturnId", "Rx_ReturnArgs");
            var (vRef_TxId, vRef_TxArgs) = pairNameTerminal.Value.GetRpcValueRefsByIdArgs("Tx_CallId", "Tx_CallArgs");

            FmuRpcClientManager.AddRxValueRefs((vRef_RxId, vRef_RxArgs));
            FmuRpcClientManager.AddTxValueRefs((vRef_TxId, vRef_TxArgs));

            SilKitRpcClientManager.AddTxRxMapping(vRef_TxId, vRef_RxId);
          }
          else if (pairNameTerminal.Value.InternalTerminalKind == InternalTerminalKind.RPC_SERVER)
          {
            FmuRpcServerManager ??= new FmuRpcManager(FmuEntity.Binding, FmuEntity_OnFmuLog);
            SilKitRpcServerManager ??= new SilKitRpcServerManager(SilKitEntity);

            var (vRef_RxId, vRef_RxArgs) = pairNameTerminal.Value.GetRpcValueRefsByIdArgs("Rx_CallId", "Rx_CallArgs");
            var (vRef_TxId, vRef_TxArgs) = pairNameTerminal.Value.GetRpcValueRefsByIdArgs("Tx_ReturnId", "Tx_ReturnArgs");

            FmuRpcServerManager.AddRxValueRefs((vRef_RxId, vRef_RxArgs));
            FmuRpcServerManager.AddTxValueRefs((vRef_TxId, vRef_TxArgs));

            SilKitRpcServerManager.AddTxRxMapping(vRef_TxId, vRef_RxId);
          }
        }

        // process can variables and remove them from the modelDescriptionVariables
        if (FmuCanManager != null) ProcessCanVariables(ref modelDescriptionVariables);
        if (FmuEthernetManager != null) ProcessEthernetVariables(ref modelDescriptionVariables);
        if (FmuLinManager != null) ProcessLinVariables(ref modelDescriptionVariables);
        if (FmuRpcClientManager != null) ProcessRpcClientVariables(ref modelDescriptionVariables);
        if (FmuRpcServerManager != null) ProcessRpcServerVariables(ref modelDescriptionVariables);
      }

      // if no CanManager, FmuRpcClientManager or FmuRpcServerManager: use the default ctor to avoid making them nullable
      FmuCanManager ??= new FmuCanManager();
      SilKitCanManager ??= new SilKitCanManager();
      FmuEthernetManager ??= new FmuEthernetManager();
      SilKitEthernetManager ??= new SilKitEthernetManager();
      FmuLinManager ??= new FmuLinManager();
      SilKitLinManager ??= new SilKitLinManager();
      FmuRpcClientManager ??= new FmuRpcManager();
      SilKitRpcClientManager ??= new SilKitRpcClientManager();
      FmuRpcServerManager ??= new FmuRpcManager();
      SilKitRpcServerManager ??= new SilKitRpcServerManager();

      PrepareConfiguredVariables(modelDescriptionVariables.Values.ToList());
      CreateSubscribersForInputTxClocks();

      SilKitCanManager.StartCanControllers();
    }
    catch (Exception e)
    {
      SilKitEntity.Logger.Log(LogLevel.Error, e.Message);
      SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      if (Environment.ExitCode == ExitCodes.Success)
      {
        Environment.ExitCode = ExitCodes.ErrorDuringInitialization;
      }

      ExitFmuImporter();
      _fmuExecutionThread?.Dispose();
      throw;
    }
  }

  private void FmuEntity_OnFmuLog(LogSeverity severity, string message)
  {
    SilKitEntity.Logger.Log(Helpers.Helpers.FmiLogLevelToSilKitLogLevel(severity), message);
  }

  // Used while the FMU is loaded. At that point, the FMU Importer did not join the SIL Kit simulation yet and
  // therefore no SIL Kit logger is available.
  private void FmuEntity_OnFmuLogToConsole(LogSeverity severity, string message)
  {
    Helpers.Helpers.LogToConsole(severity, message);
  }

  private static void LogErrorToConsole(Exception e)
  {
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine($"An error occurred: {e.Message}.\nMore information was written to the debug console.");
    Debug.WriteLine($"An error occurred: {e}.");
    Console.ResetColor();
  }

  private void FmuConfigurationAction()
  {
    if ((FmuEntity.CurrentFmuSuperState != FmuEntity.FmuSuperStates.Instantiated) ||
        (_configuredStructuralParameters == null))
    {
      throw new Exception("Either FmuConfigurationAction called when the FmuSuperState is not Instantiated or configuredStructuralParameters is null");
    }

    ApplyParameterConfiguration(_configuredStructuralParameters.Values, true);
  }
 
  private void FmuInitializationAction()
  {
    if ((FmuEntity.CurrentFmuSuperState != FmuEntity.FmuSuperStates.Initializing) ||
        (_configuredParameters == null))
    {
      throw new Exception("Either FmuInitializationAction called when the FmuSuperState is not Initializing or configuredParameters is null");
    }

    ApplyParameterConfiguration(_configuredParameters.Values, false);
  }

  private void ApplyParameterConfiguration(
    Dictionary<string, Parameter>.ValueCollection usedConfiguredParameters,
    bool isHandlingStructuredParameters)
  {
    if (usedConfiguredParameters.Count == 0)
    {
      return;
    }

    foreach (var configuredParameter in usedConfiguredParameters)
    {
      var result = FmuEntity.ModelDescription.NameToValueReference.TryGetValue(
        configuredParameter.VariableName,
        out var refValue);
      if (!result)
      {
        throw new InvalidConfigurationException(
          $"Configured parameter '{configuredParameter.VariableName}' not found in model description.");
      }

      result = FmuEntity.ModelDescription.Variables.TryGetValue(refValue, out var v);
      if (!result || (v == null))
      {
        throw new InvalidConfigurationException(
          $"Configured parameter '{configuredParameter.VariableName}' not found in model description.");
      }

      byte[] data;
      var binSizes = new List<int>();
      if (configuredParameter.Value.Value is List<object> objectList)
      {
        // the parameter is an array
        if (FmuEntity.FmiVersion == FmiVersions.Fmi2)
        {
          throw new NotSupportedException(
            $"FMI 2.0.x does not support arrays. Exception thrown by the following " +
            $"value reference: {refValue}");
        }

        if (isHandlingStructuredParameters)
        {
          // modify model description to make sure that the array lengths can be calculated correctly
          v.Start = objectList.ToArray();
        }

        data = Fmi.Supplements.Serializer.Serialize(objectList, v, binSizes);
      }
      else
      {
        if (isHandlingStructuredParameters)
        {
          // modify model description to make sure that the array lengths can be calculated correctly
          v.Start = new[] { configuredParameter.Value.Value };
        }

        data = Fmi.Supplements.Serializer.Serialize(configuredParameter.Value.Value, v, binSizes);
      }

      if (v.VariableType != VariableTypes.Binary)
      {
        FmuEntity.Binding.SetValue(refValue, data);
      }
      else
      {
        // binary type
        if (FmuEntity.FmiVersion == FmiVersions.Fmi2)
        {
          throw new NotSupportedException(
            $"FMI 2.0.x does not support the binary data type. Exception thrown by the " +
            $"following value reference: {refValue}");
        }

        FmuEntity.Binding.SetValue(refValue, data, binSizes.ToArray());
      }
    }
  }

  private static IntPtr StructureIdToIntPtr(long structureId)
  {
    return Environment.Is64BitProcess
      ? new IntPtr(structureId)
      : new IntPtr((int)structureId);
  }

  private void CreateSubscribersForVariables(
    Dictionary<long, ConfiguredVariable> configuredVariables,
    DataCategory category)
  {
    foreach (var configuredVariable in configuredVariables.Values)
    {
      SilKitDataManager.CreateSubscriber(
        configuredVariable.FmuVariableDefinition.Name,
        configuredVariable.TopicName,
        _fmuImporterConfig.Instance,
        _fmuImporterConfig.Namespace,
        new IntPtr(configuredVariable.FmuVariableDefinition.ValueReference),
        category);
    }
  }

  private void CreateSubscribersForStructures(
    Dictionary<long, ConfiguredStructure> configuredStructures,
    DataCategory category)
  {
    foreach (var configuredStructure in configuredStructures.Values)
    {
      SilKitDataManager.CreateSubscriber(
        configuredStructure.Name,
        configuredStructure.Name,
        _fmuImporterConfig.Instance,
        _fmuImporterConfig.Namespace,
        StructureIdToIntPtr(configuredStructure.StructureId),
        category);
    }
  }

  private void CreatePublishersForVariables(
    List<ConfiguredVariable> configuredVariables)
  {
    foreach (var configuredVariable in configuredVariables)
    {
      SilKitDataManager.CreatePublisher(
        configuredVariable.FmuVariableDefinition.Name,
        configuredVariable.TopicName,
        _fmuImporterConfig.Instance,
        _fmuImporterConfig.Namespace,
        StructureIdToIntPtr(configuredVariable.FmuVariableDefinition.ValueReference),
        0);
    }
  }

  private void CreatePublishersForStructures(
  Dictionary<long, ConfiguredStructure> configuredStructures)
  {
    foreach (var configuredStructure in configuredStructures.Values)
    {
      SilKitDataManager.CreatePublisher(
        configuredStructure.Name,
        configuredStructure.Name,
        _fmuImporterConfig.Instance,
        _fmuImporterConfig.Namespace,
        StructureIdToIntPtr(configuredStructure.StructureId),
        0);
    }
  }

  private void PrepareConfiguredVariables(List<Variable> modelDescriptionVariables)
  {
    if (FmuDataManager == null)
    {
      throw new NullReferenceException($"{nameof(FmuDataManager)} was null.");
    }

    FmuDataManager.Initialize(_fmuImporterConfig, _fmuImporterCommInterface, modelDescriptionVariables);

    // create subscribers for input variables, clocked input variables and input clocks
    CreateSubscribersForVariables(FmuDataManager.InputConfiguredVariables, DataCategory.Variable);
    CreateSubscribersForVariables(FmuDataManager.InputConfiguredClockedVariables, DataCategory.ClockedVariable);
    CreateSubscribersForVariables(FmuDataManager.InputConfiguredClocks, DataCategory.Clock);

    // create subscribers for input structures and input clocked structures
    CreateSubscribersForStructures(FmuDataManager.InputConfiguredStructures, DataCategory.Structure);
    CreateSubscribersForStructures(FmuDataManager.InputConfiguredClockedStructures, DataCategory.ClockedStructure);

    // create publishers for output variables, output clocked variables and output clocks
    CreatePublishersForVariables(FmuDataManager.OutputConfiguredVariables.Values.SelectMany(list => list).ToList());
    CreatePublishersForVariables(FmuDataManager.OutputConfiguredClockedVariables.Values.SelectMany(list => list).ToList());
    CreatePublishersForVariables(FmuDataManager.OutputConfiguredClocks);

    // create publishers for output structures and output clocked structures
    CreatePublishersForStructures(FmuDataManager.OutputConfiguredStructures);
    CreatePublishersForStructures(FmuDataManager.OutputConfiguredClockedStructures);
  }

  private static int canControllerId = 1;

  private void ProcessCanVariables(ref Dictionary<uint /* ValueReference */, Variable> modelDescriptionVariables)
  {
    FmuCanManager.Initialize(ref modelDescriptionVariables, InputTxClocks);

    // if any, get the terminal names with their respective vRef in/out  
    var networkNamesValueRefs = FmuEntity.GetTerminalsValueRefs();
    if (networkNamesValueRefs.Count == 0)
    {
      return;
    }

    foreach (var outVar in FmuCanManager.OutputCanVariables)
    {
      var vRefOut = outVar.ValueReference;
      if (networkNamesValueRefs.TryGetValue(vRefOut, out var networkInfo))
      {
        var networkName = networkInfo.Item1;
        var vRefIn = networkInfo.Item2;

        SilKitCanManager.CreateCanController("SilKit_CAN_CTRL_" + canControllerId, networkName, vRefOut);
        SilKitCanManager.AddCanFrameHandler(
          vRefOut,
          vRefIn,
          SilKitCanManager.FuncCanFrameHandler,
          (int)TransmitDirection.RX);
        if (SilKitEntity.Logger.GetLogLevel() is LogLevel.Trace or LogLevel.Debug)
        {
          SilKitCanManager.AddFrameTransmitHandler(
            vRefOut,
            SilKitCanManager.FuncCanFrameTransmitHandler,
            (int)(CanTransmitStatus.Transmitted | CanTransmitStatus.Canceled | CanTransmitStatus.TransmitQueueFull));
        }

        canControllerId++;
      }
    }
  }

  private static int ethernetControllerId = 1;

  private void ProcessEthernetVariables(ref Dictionary<uint /* ValueReference */, Variable> modelDescriptionVariables)
  {
    FmuEthernetManager.Initialize(ref modelDescriptionVariables, InputTxClocks);

    // if any, get the terminal names with their respective vRef in/out  
    var networkNamesValueRefs = FmuEntity.GetTerminalsValueRefs();
    if (networkNamesValueRefs.Count == 0)
    {
      return;
    }

    foreach (var outVar in FmuEthernetManager.OutputEthernetVariables)
    {
      var vRefOut = outVar.ValueReference;
      if (networkNamesValueRefs.TryGetValue(vRefOut, out var networkInfo))
      {
        var networkName = networkInfo.Item1;
        var vRefIn = networkInfo.Item2;

        SilKitEthernetManager.CreateEthernetController("SilKit_ETH_CTRL_" + ethernetControllerId, networkName, vRefOut);
        SilKitEthernetManager.AddEthernetFrameHandler(
          vRefOut,
          vRefIn,
          SilKitEthernetManager.FuncEthernetFrameHandler,
          (int)Direction.RX);
        if (SilKitEntity.Logger.GetLogLevel() is LogLevel.Trace or LogLevel.Debug)
        {
          SilKitEthernetManager.AddFrameTransmitHandler(
            vRefOut,
            SilKitEthernetManager.FuncEthernetFrameTransmitHandler,
            (int)(EthernetTransmitStatus.Transmitted | EthernetTransmitStatus.ControllerInactive | EthernetTransmitStatus.LinkDown |
                  EthernetTransmitStatus.Dropped | EthernetTransmitStatus.InvalidFrameFormat));
        }

        ethernetControllerId++;
      }
    }

    SilKitEthernetManager.ActivateEthernetControllers();
  }

  private static int linControllerId = 1;
  private const uint DefaultLinBaudRate = 19200;

  private void ProcessLinVariables(ref Dictionary<uint /* ValueReference */, Variable> modelDescriptionVariables)
  {
    FmuLinManager.Initialize(ref modelDescriptionVariables, InputTxClocks);

    var networkNamesValueRefs = FmuEntity.GetTerminalsValueRefs();
    if (networkNamesValueRefs.Count == 0)
    {
      return;
    }

    foreach (var outVar in FmuLinManager.OutputLinVariables)
    {
      var vRefOut = outVar.ValueReference;
      if (networkNamesValueRefs.TryGetValue(vRefOut, out var networkInfo))
      {
        var networkName = networkInfo.Item1;
        var vRefIn = networkInfo.Item2;

        SilKitLinManager.CreateLinController("SilKit_LIN_CTRL_" + linControllerId, networkName, vRefOut);
        SilKitLinManager.InitLinController(vRefOut, LinControllerMode.Master, DefaultLinBaudRate);
        SilKitLinManager.AddFrameStatusHandler(
          vRefOut,
          vRefIn,
          SilKitLinManager.FuncLinFrameStatusHandler);

        linControllerId++;
      }
    }
  }

  private static int rpcClientId = 1;
  private void ProcessRpcClientVariables(ref Dictionary<uint /* ValueReference */, Variable> modelDescriptionVariables)
  {
    FmuRpcClientManager.Initialize(ref modelDescriptionVariables, InputTxClocks);

    foreach (var idVar in FmuRpcClientManager.InputIdVariables)
    {
      var rpcSpec = new RpcSpec()
      {
        functionName = idVar.Value.Name.Split('.')[0], // extract the operation name
        mediaType = RpcTypes.MediaTypeRpc()
      };
      SilKitRpcClientManager.CreateRpcClient("SilKit_RPC_Client_CTRL_" + rpcClientId, rpcSpec, (IntPtr)idVar.Key, SilKitRpcClientManager.FuncRpcCallResultHandler);
      ++rpcClientId;
    }
  }

  private static int rpcServerId = 1;
  private void ProcessRpcServerVariables(ref Dictionary<uint /* ValueReference */, Variable> modelDescriptionVariables)
  {
    FmuRpcServerManager.Initialize(ref modelDescriptionVariables, InputTxClocks);

    foreach (var idVar in FmuRpcServerManager.InputIdVariables)
    {
      var rpcSpec = new RpcSpec()
      {
        functionName = idVar.Value.Name.Split('.')[0], // extract the operation name
        mediaType = RpcTypes.MediaTypeRpc()
      };
      SilKitRpcServerManager.CreateRpcServer("SilKit_RPC_Server_CTRL_" + rpcServerId, rpcSpec, (IntPtr)idVar.Key, SilKitRpcServerManager.FuncRpcCallHandler);
      ++rpcServerId;
    }
  }

  private void RecordClocksAndClockedVariables()
  {
    // retrieve and publish clock and clocked variable data
    var activeInputClocks = SilKitDataManager.LookupActiveClocks(_lastSimStep!.Value);
    var outputClocks = FmuDataManager.GetClocks(activeInputClocks); // can be clocked by input clocks

    var activeOutputClocks = outputClocks.Where(clock => clock.Item2[0] != 0).Select(clock => clock.Item1).ToHashSet();
    var outputClockedVariables = FmuDataManager.GetClockedVariableData(activeInputClocks, activeOutputClocks); // clocked by in/out clocks
    var outputClockedStructures = FmuDataManager.GetClockedStructureData(activeInputClocks);

    SilKitDataManager.PublishAll(outputClocks);
    SilKitDataManager.PublishAll(outputClockedVariables);
    SilKitDataManager.PublishAll(outputClockedStructures);

    // retrieve and send CAN frames
    var outputCan = FmuCanManager.GetCanData(InputTxClocks);
    SilKitCanManager.SendAllFrames(outputCan);

    // retrieve and send Ethernet frames
    var outputEthernet = FmuEthernetManager.GetEthernetData(InputTxClocks);
    SilKitEthernetManager.SendAllFrames(outputEthernet);

    // retrieve and send LIN frames
    var outputLin = FmuLinManager.GetLinData(InputTxClocks);
    SilKitLinManager.SendAllFrames(outputLin);

    // retrieve RPC server results from the FMU and submit them
    var rpcServerResults = FmuRpcServerManager.GetOperations(InputTxClocks);
    SilKitRpcServerManager.SubmitResult(rpcServerResults);

    // retrieve RPC client calls from the FMU and send them
    var rpcClientCalls = FmuRpcClientManager.GetOperations(InputTxClocks);
    SilKitRpcClientManager.Call(rpcClientCalls);
  }

  private void CreateSubscribersForInputTxClocks()
  {
    var variableConfigurations = _fmuImporterConfig.GetVariables();

    foreach (var clockValueRef in InputTxClocks.Keys)
    {
      var clockName = FmuEntity.ModelDescription.Variables[clockValueRef].Name;
      var topicName =
        variableConfigurations.TryGetValue(clockName, out var variableConfiguration) &&
        !string.IsNullOrEmpty(variableConfiguration.TopicName)
          ? variableConfiguration.TopicName
          : clockName;

      SilKitDataManager.CreateSubscriber(
        clockName,
        topicName,
        _fmuImporterConfig.Instance,
        _fmuImporterConfig.Namespace,
        new IntPtr(clockValueRef),
        DataCategory.InputTxClock);
    }
  }

  private bool HasPendingEventModeInputs()
  {
    var now = _lastSimStep!.Value;
    return SilKitDataManager.HasDataUpTo(now, DataCategory.Clock, DataCategory.ClockedVariable, DataCategory.ClockedStructure) ||
           SilKitCanManager.HasPendingCanData(now) ||
           SilKitEthernetManager.HasPendingEthernetData(now) ||
           SilKitLinManager.HasPendingLinData(now) ||
           SilKitRpcClientManager.HasPendingEvents(now) ||
           SilKitRpcServerManager.HasPendingEvents(now);
  }

  private bool HasPendingInputTxClocks()
  {
    return SilKitDataManager.LookupActiveClocks(_lastSimStep!.Value, DataCategory.InputTxClock).Count > 0;
  }

  private void ApplyInputTxClocks()
  {
    var receivedSilKitTxClocks = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.InputTxClock);
    SilKitDataManager.ClearDataUpTo(_lastSimStep!.Value, DataCategory.InputTxClock);

    foreach (var (clockValueRef, data) in receivedSilKitTxClocks)
    {
      if (data.Length == 0 || data[0] == 0)
      {
        continue;
      }

      FmuEntity.Binding.SetValue((uint)clockValueRef, new byte[] { 1 });
      InputTxClocks[(uint)clockValueRef] = true;
    }
  }

  private void ApplyClocksAndClockedInputs()
  {
    // handle classic clocks and clocked variables/structures
    var receivedSilKitClocks = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.Clock);
    var receivedSilKitClockedData = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.ClockedVariable);
    var receivedSilKitClockedStruct = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.ClockedStructure);

    FmuDataManager.SetData(receivedSilKitClocks);
    FmuDataManager.SetData(receivedSilKitClockedData);
    FmuDataManager.SetData(receivedSilKitClockedStruct);

    // handle received CAN frames
    var receivedSilKitCanData = SilKitCanManager.RetrieveReceivedCanData(_lastSimStep!.Value);
    FmuCanManager.SetCanData(receivedSilKitCanData);

    // handle received Ethernet frames
    var receivedSilKitEthernetData = SilKitEthernetManager.RetrieveReceivedEthernetData(_lastSimStep!.Value);
    FmuEthernetManager.SetEthernetData(receivedSilKitEthernetData);

    // handle received LIN frames
    var receivedSilKitLinData = SilKitLinManager.RetrieveReceivedLinData(_lastSimStep!.Value);
    FmuLinManager.SetLinData(receivedSilKitLinData);

    // handle client RPC results
    var recvRpcResults = SilKitRpcClientManager.RetrieveReceivedRpcEvents(_lastSimStep!.Value);
    FmuRpcClientManager.SetData(recvRpcResults);

    // handle server RPC calls
    var recvRpcCalls = SilKitRpcServerManager.RetrieveReceivedRpcCalls(_lastSimStep!.Value);
    FmuRpcServerManager.SetData(recvRpcCalls);
  }

  public void StartSimulation()
  {
    SilKitEntity.Logger.Log(LogLevel.Info, "Starting Simulation.");
    ulong stepDuration;
    if (_fmuImporterConfig.StepSize != null)
    {
      stepDuration = _fmuImporterConfig.StepSize.Value;
    }
    else
    {
      var fmuStepSize = FmuEntity.GetStepSize();
      stepDuration = fmuStepSize.HasValue
                       ? Helpers.Helpers.FmiTimeToSilKitTime(fmuStepSize.Value)
                       : Helpers.Helpers.DefaultSimStepDuration;
    }

    var startSkipped = false;
    try
    {
      // StartLifecycle does not block; the lock ensures that RequestStop either prevents the start or sees it
      lock (_stopRequestLock)
      {
        if (_stopRequested)
        {
          SilKitEntity.Logger.Log(LogLevel.Info, "The simulation is not started because a stop was requested.");
          startSkipped = true;
          return;
        }

        SilKitEntity.StartSimulation(OnSimulationStepWrapper, stepDuration);
        CurrentSilKitStatus = SilKitStatus.LifecycleStarted;
      }

      SilKitEntity.WaitForLifecycleToComplete();
      CurrentSilKitStatus = SilKitStatus.ShutDown;
    }
    catch (Exception e)
    {
      SilKitEntity.Logger.Log(LogLevel.Error, e.Message);
      SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      if (Environment.ExitCode == ExitCodes.Success)
      {
        Environment.ExitCode = ExitCodes.ErrorDuringSimulation;
      }
    }
    finally
    {
      ExitFmuImporter();
      if (CurrentSilKitStatus != SilKitStatus.ShutDown && !startSkipped)
      {
        SilKitEntity.WaitForLifecycleToComplete();
      }
    }
  }

  private ulong? _initialSimTime;
  private ulong? _lastSimStep;
  private Stopwatch? _stopWatch;
  private long _nextSimTime;

  private void OnSimulationStepWrapper(ulong nowInNs, ulong durationInNs)
  {
    try
    {
      // In synchronized mode, this moves the step from the SIL Kit worker thread to the FMU thread
      RunOnFmuThread(() => OnSimulationStep(nowInNs, durationInNs));
    }
    catch (Exception e)
    {
      SilKitEntity.Logger.Log(LogLevel.Error, e.Message);
      SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      if (Environment.ExitCode == ExitCodes.Success)
      {
        Environment.ExitCode = ExitCodes.ErrorDuringUserCallbackExecution;
      }

      ExitFmuImporter();
    }
  }

  private void OnSimulationStep(ulong nowInNs, ulong durationInNs)
  {
    var eventEncountered = false;
    var discreteStatesNeedUpdate = true;
    double lastSuccesfullTime = 0;
    var terminateRequested = false;

    if (FmuDataManager == null)
    {
      throw new NullReferenceException($"{nameof(FmuDataManager)} was null.");
    }

    if (FmuEntity.CurrentFmuSuperState == FmuEntity.FmuSuperStates.Terminated)
    {
      ExitFmuImporter();
      return;
    }

    // wall-clock alignment init
    if (SilKitEntity.TimeSyncMode == TimeSyncModes.Unsynchronized)
    {
      long elapsedTime;
      if (_stopWatch == null)
      {
        _stopWatch = new Stopwatch();
        _stopWatch.Start();
        elapsedTime = 0;
      }
      else
      {
        elapsedTime = _stopWatch.ElapsedMilliseconds;
      }

      // in ms
      var deltaToNextSimStep = _nextSimTime - (elapsedTime * 1_000_000);
      // TODO improve timer performance to decrease threshold (ms is a lot)
      if (deltaToNextSimStep > 2 * 1_000_000 /* 2 ms in ns */)
      {
        new ManualResetEvent(false).WaitOne((int)(deltaToNextSimStep / 1_000_000));
      }

      if (IsSimulationStopped())
      {
        return;
      }

      _nextSimTime += (long)durationInNs;
    }

    if (_initialSimTime == null)
    {
      _lastSimStep = nowInNs;
      _initialSimTime = nowInNs;

      if (FmuEntity.ModelDescription.CoSimulation.hasEventMode)
      {
        ApplyClocksAndClockedInputs();
        ApplyInputTxClocks();

        RecordClocksAndClockedVariables();

        do
        {
          FmuEntity.UpdateDiscreteStates(out discreteStatesNeedUpdate, out terminateRequested);

          RecordClocksAndClockedVariables();
          SilKitDataManager.ClearDataUpTo(
            _lastSimStep!.Value,
            DataCategory.Clock,
            DataCategory.ClockedVariable,
            DataCategory.ClockedStructure);

          if (terminateRequested)
          {
            SilKitCanManager.StopCanControllers();
            SilKitEthernetManager.DeactivateEthernetControllers();
            FmuEntity.Terminate();
            ExitFmuImporter();
            return;
          }

        } while (discreteStatesNeedUpdate);

        FmuEntity.EnterStepMode();
      }

      // However, publish all initial output variable values
      var initialData = FmuDataManager.GetVariableOutputData();
      SilKitDataManager.PublishAll(initialData);
      return;
    }

    // set all data that was received up to the current simulation time (~lastSimStep) of the FMU
    var receivedSilKitData = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.Variable);
    var receivedSilKitDataStruct = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.Structure);

    FmuDataManager.SetData(receivedSilKitData);
    FmuDataManager.SetData(receivedSilKitDataStruct);

    SilKitDataManager.ClearDataUpTo(_lastSimStep!.Value, DataCategory.Variable, DataCategory.Structure);

    // apply clocks, clocked inputs and bus / RPC events received up to the current simulation time in Event Mode
    // before the step; skipped if nothing is pending
    if (FmuEntity.ModelDescription.CoSimulation.hasEventMode && HasPendingEventModeInputs())
    {
      FmuEntity.EnterEventMode();
      ApplyClocksAndClockedInputs();

      RecordClocksAndClockedVariables();

      // some FMUs only process the applied clocks and clocked inputs during UpdateDiscreteStates
      do
      {
        FmuEntity.UpdateDiscreteStates(out discreteStatesNeedUpdate, out terminateRequested);

        // publish the clocks and clocked variables (incl. bus frames and RPC operations) raised by the FMU
        RecordClocksAndClockedVariables();

        if (terminateRequested)
        {
          SilKitCanManager.StopCanControllers();
          SilKitEthernetManager.DeactivateEthernetControllers();
          FmuEntity.Terminate();
          ExitFmuImporter();
          return;
        }
      } while (discreteStatesNeedUpdate);

      FmuEntity.EnterStepMode();

      SilKitDataManager.ClearDataUpTo(_lastSimStep!.Value, DataCategory.Clock, DataCategory.ClockedVariable, DataCategory.ClockedStructure);
    }

    _lastSimStep = nowInNs;

    if (_initialSimTime > 0)
    {
      // apply offset to initial time in hop-on scenario
      nowInNs -= _initialSimTime.Value;
    }

    // Calculate simulation step
    var fmiNow = Helpers.Helpers.SilKitTimeToFmiTime(nowInNs - durationInNs);
    try
    {
      
      FmuEntity.DoStep(
        fmiNow,
        Helpers.Helpers.SilKitTimeToFmiTime(durationInNs),
        out lastSuccesfullTime,
        out eventEncountered,
        out terminateRequested);

      // Retrieve and publish non-structured variables
      var currentOutputData = FmuDataManager.GetVariableOutputData();
      SilKitDataManager.PublishAll(currentOutputData);

      // Retrieve and publish structures
      var currentStructureOutputData = FmuDataManager.GetStructureOutputData();
      SilKitDataManager.PublishAll(currentStructureOutputData);

      if (terminateRequested)
      {
        SilKitCanManager.StopCanControllers();
        SilKitEthernetManager.DeactivateEthernetControllers();
        FmuEntity.Terminate();
        ExitFmuImporter();
        return;
      }

      // enter the Event Mode if requested by the FMU or if input Tx clocks must be activated
      if (FmuEntity.ModelDescription.CoSimulation.hasEventMode &&
          (eventEncountered || HasPendingInputTxClocks() || HasPendingEventModeInputs()) &&
          (FmuEntity.Binding.CurrentState != InternalFmuStates.Terminated))
      {
        FmuEntity.EnterEventMode();

        // set all data that was received up to the current simulation time (~lastSimStep) of the FMU
        var receivedSilKitDataEventMode = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.Variable);
        var receivedSilKitDataStructEventMode = SilKitDataManager.RetrieveReceivedData(_lastSimStep!.Value, DataCategory.Structure);

        FmuDataManager.SetData(receivedSilKitDataEventMode);
        FmuDataManager.SetData(receivedSilKitDataStructEventMode);

        SilKitDataManager.ClearDataUpTo(_lastSimStep!.Value, DataCategory.Variable, DataCategory.Structure);

        ApplyClocksAndClockedInputs();
        ApplyInputTxClocks();

        RecordClocksAndClockedVariables();

        do
        {
          FmuEntity.UpdateDiscreteStates(out discreteStatesNeedUpdate, out terminateRequested);

          RecordClocksAndClockedVariables();
          // clear internal buffer after setting and getting values
          SilKitDataManager.ClearDataUpTo(_lastSimStep!.Value, 
            DataCategory.Clock, DataCategory.ClockedVariable, DataCategory.ClockedStructure);

          if (terminateRequested)
          {
            SilKitCanManager.StopCanControllers();
            SilKitEthernetManager.DeactivateEthernetControllers();
            FmuEntity.Terminate();
            ExitFmuImporter();
            return;
          }

        } while (discreteStatesNeedUpdate);

        // Retrieve and publish non-structured variables
        var currentOutputDataEventMode = FmuDataManager.GetVariableOutputData();
        SilKitDataManager.PublishAll(currentOutputDataEventMode);

        // Retrieve and publish structures
        var currentStructureOutputDataEventMode = FmuDataManager.GetStructureOutputData();
        SilKitDataManager.PublishAll(currentStructureOutputDataEventMode);

        FmuEntity.EnterStepMode();
      }
    }
    catch (Exception e)
    {
      SilKitEntity.Logger.Log(LogLevel.Error, e.Message);
      SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      ExitFmuImporter();
      if (Environment.ExitCode == ExitCodes.Success)
      {
        Environment.ExitCode = ExitCodes.ErrorDuringFmuSimulationStepExecution;
      }

      return;
    }

    var stopTime = FmuEntity.GetStopTime();
    if (stopTime.HasValue)
    {
      if (Helpers.Helpers.SilKitTimeToFmiTime(nowInNs) >= stopTime)
      {
        // stop the SIL Kit simulation
        SilKitEntity.StopSimulation("FMU stopTime reached.");
        _stopWatch?.Stop();
        _stopWatch = null;
      }
    }
  }

  private bool IsSimulationStopped()
  {
    return (FmuEntity.CurrentFmuSuperState == FmuEntity.FmuSuperStates.Terminated) ||
           (CurrentSilKitStatus == SilKitStatus.Stopped) ||
           (CurrentSilKitStatus == SilKitStatus.ShutDown);
  }

  // Runs on the FMU thread, or inline in legacy thread mode
  private void RunOnFmuThread(Action action)
  {
    if (_fmuExecutionThread != null)
    {
      _fmuExecutionThread.Invoke(action);
    }
    else
    {
      action();
    }
  }

  private T RunOnFmuThread<T>(Func<T> func)
  {
    return _fmuExecutionThread != null ? _fmuExecutionThread.Invoke(func) : func();
  }

  /// <returns>
  ///   false if the SIL Kit lifecycle was started but the simulation is not running yet
  /// </returns>
  public bool RequestStop(string reason)
  {
    lock (_stopRequestLock)
    {
      _stopRequested = true;
      if (CurrentSilKitStatus != SilKitStatus.LifecycleStarted)
      {
        // not started yet (StartSimulation will not start it) or already stopped
        SilKitEntity.Logger.Log(LogLevel.Info, reason);
        return true;
      }
    }

    Participant.ParticipantStates state;
    try
    {
      state = SilKitEntity.GetLifecycleState();
    }
    catch (Exception e)
    {
      SilKitEntity.Logger.Log(LogLevel.Warn, $"{reason} Failed to retrieve the SIL Kit lifecycle state: {e.Message}");
      SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      // see the default case below
      SilKitEntity.StopRealTimeStepping();
      return false;
    }

    switch (state)
    {
      case Participant.ParticipantStates.Running:
      case Participant.ParticipantStates.Paused:
      case Participant.ParticipantStates.Error: // SIL Kit shuts a participant in the error state down
        SilKitEntity.Logger.Log(LogLevel.Info, $"{reason} Stopping the simulation.");
        try
        {
          SilKitEntity.StopSimulation(reason);
        }
        catch (Exception e)
        {
          SilKitEntity.Logger.Log(LogLevel.Warn, $"Failed to stop the simulation: {e.Message}");
          SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
          if (!IsLifecycleEnding())
          {
            // the simulation is still running: the caller must take the fallback, which needs the step loop ended
            SilKitEntity.StopRealTimeStepping();
            return false;
          }

          // the simulation stopped on its own in the meantime
        }

        return true;
      case Participant.ParticipantStates.Stopping:
      case Participant.ParticipantStates.Stopped:
      case Participant.ParticipantStates.ShuttingDown:
      case Participant.ParticipantStates.Shutdown:
      case Participant.ParticipantStates.Aborting:
        // the simulation already stops
        SilKitEntity.Logger.Log(LogLevel.Info, reason);
        return true;
      default:
        // In unsynchronized mode, the starting handler may already have started (or may still start) the real-time
        // step loop on the FMU thread before the participant reaches Running: end it so that TerminateFmu can run
        SilKitEntity.StopRealTimeStepping();
        return false;
    }
  }

  private bool IsLifecycleEnding()
  {
    try
    {
      return SilKitEntity.GetLifecycleState() is Participant.ParticipantStates.Stopping
               or Participant.ParticipantStates.Stopped
               or Participant.ParticipantStates.ShuttingDown
               or Participant.ParticipantStates.Shutdown
               or Participant.ParticipantStates.Aborting;
    }
    catch (Exception e)
    {
      SilKitEntity.Logger.Log(LogLevel.Debug, $"Failed to retrieve the SIL Kit lifecycle state: {e}");
      return false;
    }
  }

  /// <summary>
  ///   Terminates and frees the FMU without stopping the SIL Kit lifecycle.
  ///   Used before exiting the process if the simulation could not be stopped,
  ///   so that the FMU is not left instantiated when the process exits.
  /// </summary>
  public void TerminateFmu()
  {
    // In legacy thread mode, a real-time step may still be running on a thread-pool thread
    SilKitEntity.StopRealTimeSteppingAndWait();

    // Check and act in one FMU thread call, so that this does not race with ExitFmuImporter on the main thread
    RunOnFmuThread(
      () =>
      {
        try
        {
          TerminateFmuIfInitialized();
        }
        finally
        {
          FmuEntity.Dispose();
        }
      });
  }

  // Must run on the FMU thread (see RunOnFmuThread) so that the state check and Terminate are not interleaved with
  // another termination
  private void TerminateFmuIfInitialized()
  {
    if ((FmuEntity.CurrentFmuSuperState == FmuEntity.FmuSuperStates.Initialized) &&
        !(FmuEntity.Binding.CurrentState is
            InternalFmuStates.TerminatedWithError or InternalFmuStates.Terminated or InternalFmuStates.Freed))
    {
      // The SIL Kit managers do not exist yet if the FMU Importer failed to join the simulation.
      // A failure there must not prevent the FMU termination.
      try
      {
        SilKitCanManager?.StopCanControllers();
      }
      catch (Exception e)
      {
        SilKitEntity.Logger.Log(LogLevel.Warn, $"Failed to stop the CAN controllers: {e.Message}");
        SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      }

      try
      {
        SilKitEthernetManager?.DeactivateEthernetControllers();
      }
      catch (Exception e)
      {
        SilKitEntity.Logger.Log(LogLevel.Warn, $"Failed to deactivate the Ethernet controllers: {e.Message}");
        SilKitEntity.Logger.Log(LogLevel.Debug, e.ToString());
      }

      FmuEntity.Terminate();
      // FreeInstance will be called by the dispose pattern
    }
  }

  public void ExitFmuImporter()
  {
    if (FmuEntity == null)
    {
      return;
    }

    // In legacy thread mode, a real-time step may still be running on a thread-pool thread.
    // Before the SIL Kit initialization, SilKitEntity may be null and the step loop cannot run.
    if (CurrentSilKitStatus != SilKitStatus.Uninitialized)
    {
      SilKitEntity.StopRealTimeSteppingAndWait();
    }

    RunOnFmuThread(TerminateFmuIfInitialized);

    switch (CurrentSilKitStatus)
    {
      case SilKitStatus.Uninitialized:
      case SilKitStatus.Initialized:
        // NOP - SIL Kit did not start a lifecycle yet
        break;
      case SilKitStatus.LifecycleStarted:
        try
        {
          SilKitEntity.StopSimulation("FMU Importer is exiting.");
        }
        finally
        {
          CurrentSilKitStatus = SilKitStatus.Stopped;
        }

        break;
      case SilKitStatus.Stopped:
      case SilKitStatus.ShutDown:
        // NOP - SIL Kit already stopped
        break;
      default:
        throw new ArgumentOutOfRangeException();
    }
  }

#region IDisposable

  ~FmuImporter()
  {
    Dispose(false);
  }

  private void ReleaseUnmanagedResources()
  {
  }

  private bool _disposedValue;

  protected virtual void Dispose(bool disposing)
  {
    if (!_disposedValue)
    {
      // set first, so that a retry after a throwing FMU cleanup does not dispose the FMU thread twice
      _disposedValue = true;

      if (disposing)
      {
        // dispose managed objects

        try
        {
          // cleanup FMU - on the FMU thread, this is queued behind any work still running there
          // (e.g. a step that is unwinding after the FMU requested termination)
          RunOnFmuThread(() => FmuEntity.Dispose());
        }
        finally
        {
          // stop and join the FMU thread before SIL Kit is torn down, which it may still be using
          _fmuExecutionThread?.Dispose();

          // cleanup SIL Kit
          SilKitDataManager.Dispose();
          SilKitEntity.Dispose();
        }
      }

      ReleaseUnmanagedResources();
    }
  }

  public void Dispose()
  {
    Dispose(true);
    GC.SuppressFinalize(this);
  }

#endregion IDisposable
}
