// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using SilKit.Services.Orchestration;

namespace FmuImporter.SilKit;

public class RealTimeService : ITimeSyncService
{
  // Set by default; null in legacy thread mode (--legacy-thread-mode)
  private readonly FmuExecutionThread? _fmuExecutionThread;

  private ulong _stepSize;
  private SimulationStepHandler? _stepHandler;
  private volatile bool _isRunning;

  // Once stopped, the service does not start anymore (Stop may be called before the starting handler calls Start)
  private readonly object _runStateLock = new();
  private bool _isStopped;

  private ulong _targetSimTime;

  // Legacy thread mode only: the step loop, so that a stop can wait for the step in progress
  private Task? _legacyLoopTask;

  // Legacy thread mode only: set on the thread that runs a step
  [ThreadStatic] private static bool t_isInStep;

  public RealTimeService(FmuExecutionThread? fmuExecutionThread)
  {
    _fmuExecutionThread = fmuExecutionThread;
  }

  public void SetSimulationStepHandler(SimulationStepHandler simulationStepHandler, ulong initialStepSize)
  {
    _stepHandler = simulationStepHandler;
    _stepSize = initialStepSize;
  }

  public Task Start()
  {
    if (_stepHandler == null)
    {
      throw new Exception("Must call SetSimulationStepHandler before starting.");
    }

    lock (_runStateLock)
    {
      if (_isStopped)
      {
        return Task.CompletedTask;
      }

      _isRunning = true;

      if (_fmuExecutionThread == null)
      {
        // Legacy thread mode: each step runs on a thread-pool thread.
        // Assigned under the lock so that WaitForStepsToEnd sees the task once the loop may run.
        _legacyLoopTask = Task.Run(
          async () =>
          {
            while (_isRunning)
            {
              await DoStep();
            }
          });
        return _legacyLoopTask;
      }
    }

    // Default: the whole step loop runs on the FMU thread
    return _fmuExecutionThread.Post(
      () =>
      {
        while (_isRunning)
        {
          _stepHandler!.Invoke(_targetSimTime, _stepSize);
          _targetSimTime += _stepSize;
        }
      });
  }

  public void Stop()
  {
    lock (_runStateLock)
    {
      _isStopped = true;
      _isRunning = false;
    }
  }

  /// <summary>
  ///   Stops the step loop and, in legacy thread mode, waits for the step in progress to end, so that the FMU can be
  ///   terminated and freed afterwards. In the default mode, the steps run on the FMU thread, which already serializes
  ///   them with the FMU teardown. Does not wait if called from a step.
  /// </summary>
  public void StopAndWaitForStepsToEnd()
  {
    Task? loopTask;
    lock (_runStateLock)
    {
      _isStopped = true;
      _isRunning = false;
      loopTask = _legacyLoopTask;
    }

    if (loopTask == null || t_isInStep)
    {
      return;
    }

    try
    {
      loopTask.Wait();
    }
    catch (AggregateException)
    {
      // a failing step is already handled by the continuation in SilKitEntity
    }
  }

  private async Task DoStep()
  {
    await Task.Run(
      () =>
      {
        t_isInStep = true;
        try
        {
          _stepHandler!.Invoke(_targetSimTime, _stepSize);
          _targetSimTime += _stepSize;
        }
        finally
        {
          t_isInStep = false;
        }
      });
  }
}
