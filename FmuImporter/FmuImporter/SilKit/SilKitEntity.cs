// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using SilKit;
using SilKit.Config;
using SilKit.Services.Can;
using SilKit.Services.Ethernet;
using SilKit.Services.Logger;
using SilKit.Services.Lin;
using SilKit.Services.Orchestration;
using SilKit.Services.PubSub;
using SilKit.Services.Rpc;
using SilKit.Supplements.VendorData;
using System;

namespace FmuImporter.SilKit;

public enum TimeSyncModes
{
  Synchronized,
  Unsynchronized
}

public class SilKitEntity : IDisposable
{
  private readonly Participant _participant;
  private readonly ILifecycleService _lifecycleService;
  private readonly ITimeSyncService _timeSyncService;
  public TimeSyncModes TimeSyncMode { get; }
  public ILogger Logger { get; set; }

  public SilKitEntity(
    string configurationPath,
    string participantName,
    LifecycleService.LifecycleConfiguration.Modes lifecycleMode,
    TimeSyncModes timeSyncMode,
    FmuExecutionThread? fmuExecutionThread)
  {
    TimeSyncMode = timeSyncMode;

    var wrapper = SilKitWrapper.Instance;
    ParticipantConfiguration config;

    config = wrapper.GetConfigurationFromFile(configurationPath);

    var lc = new LifecycleService.LifecycleConfiguration(lifecycleMode);

    _participant = wrapper.CreateParticipant(config, participantName);
    _lifecycleService = _participant.CreateLifecycleService(lc);
    switch (timeSyncMode)
    {
      case TimeSyncModes.Synchronized:
        _timeSyncService = _lifecycleService.CreateTimeSyncService();
        break;
      case TimeSyncModes.Unsynchronized:
        var realTimeService = new RealTimeService(fmuExecutionThread);
        _timeSyncService = realTimeService;
        // End the step loop also if the simulation is stopped externally
        _lifecycleService.SetStopHandler(realTimeService.Stop);
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(timeSyncMode), timeSyncMode, "Invalid time synchronization mode.");
    }

    _lifecycleService.SetStartingHandler(OnSimulationStarting);

    // get logger
    Logger = _participant.GetLogger();
    config.Dispose();
  }

  #region service creation
  public IRpcClient CreateRpcClient(string controllerName, RpcSpec dataSpec, IntPtr resultHandlerContext,
    RpcCallResultHandler handler)
  {
    return _participant.CreateRpcClient(controllerName, dataSpec, resultHandlerContext, handler);
  }

  public IRpcServer CreateRpcServer(string controllerName, RpcSpec dataSpec, IntPtr context, RpcCallHandler callHandler)
  {
    return _participant.CreateRpcServer(controllerName, dataSpec, context, callHandler);
  }

  public ICanController CreateCanController(string controllerName, string networkName)
  {
    return _participant.CreateCanController(controllerName, networkName);
  }

  public IEthernetController CreateEthernetController(string controllerName, string networkName)
  {
    return _participant.CreateEthernetController(controllerName, networkName);
  }

  public ILinController CreateLinController(string controllerName, string networkName)
  {
    return _participant.CreateLinController(controllerName, networkName);
  }

  public IDataPublisher CreateDataPublisher(
    string serviceName,
    string topicName,
    string? instanceName,
    string? namespaceName,
    byte historySize)
  {
    var labels = new List<PubSubSpec.MatchingLabel>();
    if (!string.IsNullOrEmpty(instanceName))
    {
      labels.Add(
        new PubSubSpec.MatchingLabel()
        {
          Key = PubSubSpec.InstanceKey,
          Value = instanceName,
          Kind = PubSubSpec.MatchingLabel.Kinds.Optional
        });
    }

    if (!string.IsNullOrEmpty(namespaceName))
    {
      labels.Add(
        new PubSubSpec.MatchingLabel()
        {
          Key = PubSubSpec.NamespaceKey,
          Value = namespaceName,
          Kind = PubSubSpec.MatchingLabel.Kinds.Optional
        });
    }

    var dataSpec = new PubSubSpec(topicName, Vector.MediaTypeData, labels);

    return _participant.CreateDataPublisher(serviceName, dataSpec, historySize);
  }

  public IDataSubscriber CreateDataSubscriber(
    string serviceName,
    string topicName,
    string? instanceName,
    string? namespaceName,
    IntPtr context,
    DataMessageHandler handler)
  {
    var labels = new List<PubSubSpec.MatchingLabel>();

    if (!string.IsNullOrEmpty(instanceName))
    {
      labels.Add(
        new PubSubSpec.MatchingLabel()
        {
          Key = PubSubSpec.InstanceKey,
          Value = instanceName,
          Kind = PubSubSpec.MatchingLabel.Kinds.Optional
        });
    }

    if (!string.IsNullOrEmpty(namespaceName))
    {
      labels.Add(
        new PubSubSpec.MatchingLabel()
        {
          Key = PubSubSpec.NamespaceKey,
          Value = namespaceName,
          Kind = PubSubSpec.MatchingLabel.Kinds.Optional
        });
    }

    var dataSpec = new PubSubSpec(topicName, Vector.MediaTypeData, labels);

    return _participant.CreateDataSubscriber(
      serviceName,
      dataSpec,
      context,
      handler);
  }

#endregion service creation

#region simulation control

  public void StartSimulation(SimulationStepHandler simulationStepHandler, ulong initialStepSizeInNs)
  {
    _timeSyncService.SetSimulationStepHandler(simulationStepHandler, initialStepSizeInNs);
    _lifecycleService.StartLifecycle();
  }

  public void WaitForLifecycleToComplete()
  {
    _lifecycleService.WaitForLifecycleToComplete();
  }

  public Participant.ParticipantStates GetLifecycleState()
  {
    return _lifecycleService.State();
  }

  public void StopSimulation(string reason)
  {
    _lifecycleService.Stop(reason);
    if (TimeSyncMode == TimeSyncModes.Unsynchronized)
    {
      ((RealTimeService)_timeSyncService).Stop();
    }
  }

  /// <summary>
  ///   Ends the real-time step loop in unsynchronized mode without stopping the SIL Kit lifecycle.
  ///   The loop does not start anymore afterwards. Does nothing in synchronized mode.
  /// </summary>
  public void StopRealTimeStepping()
  {
    if (TimeSyncMode == TimeSyncModes.Unsynchronized)
    {
      ((RealTimeService)_timeSyncService).Stop();
    }
  }

  /// <summary>
  ///   Ends the real-time step loop in unsynchronized mode and waits for the step in progress in legacy thread mode
  ///   (see RealTimeService.StopAndWaitForStepsToEnd). Does nothing in synchronized mode.
  /// </summary>
  public void StopRealTimeSteppingAndWait()
  {
    if (TimeSyncMode == TimeSyncModes.Unsynchronized)
    {
      ((RealTimeService)_timeSyncService).StopAndWaitForStepsToEnd();
    }
  }

  private void OnSimulationStarting()
  {
    // only occurs if virtual time synchronization is inactive
    try
    {
      ((RealTimeService)_timeSyncService)
        .Start()
        .ContinueWith(
          (t) =>
          {
            if (t.IsFaulted)
            {
              if (t.Exception != null)
              {
                Logger.Log(LogLevel.Error, t.Exception.Message);
                Logger.Log(LogLevel.Debug, t.Exception.ToString());
                // NB: Current options are to either call "Error" and stall or call "Stop" (at the cost of not being able to see the error in the exit code)
                // Since we do not want to stall, we call "Stop" here.
                _lifecycleService.Stop(t.Exception.Message);
              }
            }
          });
    }
    catch (Exception e)
    {
      Logger.Log(LogLevel.Error, e.Message);
      Logger.Log(LogLevel.Debug, e.ToString());
      throw;
    }
  }

#endregion simulation control

#region IDisposable

  ~SilKitEntity()
  {
    Dispose(false);
  }

  private void ReleaseUnmanagedResources()
  {
  }

  private bool _disposedValue;

  protected void Dispose(bool disposing)
  {
    if (!_disposedValue)
    {
      if (disposing)
      {
        // dispose managed objects
        _participant.Dispose();
      }

      ReleaseUnmanagedResources();
      _disposedValue = true;
    }
  }

  public void Dispose()
  {
    Dispose(true);
    GC.SuppressFinalize(this);
  }

#endregion
}
