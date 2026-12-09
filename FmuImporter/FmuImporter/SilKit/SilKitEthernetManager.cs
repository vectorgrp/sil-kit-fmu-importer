// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using Fmi.FmiModel.Internal;
using SilKit.Services.Ethernet;
using SilKit.Services.Logger;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FmuImporter.SilKit;

public class SilKitEthernetManager
{
  private readonly SilKitEntity _silKitEntity;
  private readonly DataConverter _dc;
  private readonly object _ethControllersLock = new();
  private Dictionary<uint /* vRefOut Tx_Data*/, IEthernetController> EthControllers { get; }
  private BusFrameBuffer EthBuffer { get; }

  // default ctor if no Ethernet traffic to manage
  public SilKitEthernetManager()
  {
    _silKitEntity = null!;
    _dc = null!;
    EthControllers = new Dictionary<uint, IEthernetController>();
    EthBuffer = new BusFrameBuffer();
  }

  public SilKitEthernetManager(SilKitEntity silKitEntity)
  {
    _silKitEntity = silKitEntity;
    _dc = new DataConverter();

    EthBuffer = new BusFrameBuffer(_silKitEntity.TimeSyncMode == TimeSyncModes.Unsynchronized);

    EthControllers = new Dictionary<uint, IEthernetController>();
  }

  #region service creation
  public bool CreateEthernetController(string controllerName, string networkName, uint vRefOut)
  {
    var ethernetController = _silKitEntity.CreateEthernetController(controllerName, networkName);
    lock (_ethControllersLock)
    {
      return EthControllers.TryAdd(vRefOut, ethernetController);
    }
  }

  public void ActivateEthernetControllers()
  {
    lock (_ethControllersLock)
    {
      foreach (var ethernetController in EthControllers.Values)
      {
        ethernetController.Activate();
      }
    }
  }

  public void DeactivateEthernetControllers()
  {
    lock (_ethControllersLock)
    {
      foreach (var ethernetController in EthControllers.Values)
      {
        ethernetController.Deactivate();
      }
    }
  }

  public UInt64 AddEthernetFrameHandler(uint vRef, uint vRefIn, EthernetFrameHandler handler, byte directionMask)
  {
    IEthernetController? ethernetController;
    lock (_ethControllersLock)
    {
      EthControllers.TryGetValue(vRef, out ethernetController);
    }
    if (ethernetController == null)
    {
      throw new NullReferenceException($"No Ethernet controller found for value reference {vRef}");
    }
    return ethernetController.AddFrameHandler((IntPtr)vRefIn, handler, directionMask);
  }

  public UInt64 AddFrameTransmitHandler(uint vRef, EthernetFrameTransmitHandler handler, UInt32 statusMask)
  {
    IEthernetController? ethernetController;
    lock (_ethControllersLock)
    {
      EthControllers.TryGetValue(vRef, out ethernetController);
    }
    if (ethernetController == null)
    {
      throw new NullReferenceException($"No Ethernet controller found for value reference {vRef}");
    }
    return ethernetController.AddFrameTransmitHandler((IntPtr)vRef, handler, statusMask);
  }

  public void SendAllFrames(List<Tuple<uint, byte[]>> ethFrames)
  {
    foreach (var pairRefOperation in ethFrames)
    {
      var vRef = pairRefOperation.Item1;
      var binary = pairRefOperation.Item2;

      var offset = 0;
      while (offset < binary.Length)
      {
        // at least the common header (OP Code + Length = 8 bytes)
        if (binary.Length - offset < 8)
        {
          _silKitEntity.Logger.Log(LogLevel.Warn, $"Incomplete Ethernet Bus Operation header on Tx_Data with value " +
            $"reference {vRef}. {binary.Length - offset} trailing bytes could not be parsed and are ignored.");
          break;
        }

        // OP Code : 4 first bytes
        var operation = (EthernetOperations)BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(offset, 4));
        // Length : next 4 bytes
        var operationLength = BinaryPrimitives.ReadUInt32LittleEndian(binary.AsSpan(offset + 4, 4));

        // the Length must at least cover the common header and must not exceed the remaining bytes
        if (operationLength < 8 || offset + operationLength > binary.Length)
        {
          _silKitEntity.Logger.Log(LogLevel.Warn, $"Malformed Ethernet Bus Operation on Tx_Data with value " +
            $"reference {vRef}. The operation Length field is {operationLength} but {binary.Length - offset} " +
            $"bytes remain. The rest of the binary is ignored.");
          break;
        }

        // extract the bytes belonging to this single operation
        var operationBytes = new byte[operationLength];
        Array.Copy(binary, offset, operationBytes, 0, (int)operationLength);

        ProcessOperation(vRef, operation, operationBytes);

        offset += (int)operationLength;
      }
    }
  }

  private void ProcessOperation(uint vRef, EthernetOperations operation, byte[] operationBytes)
  {
    switch (operation)
    {
      case EthernetOperations.Format_Error:
        {
          // log the whole operation that caused the error. Data starts after 29 bytes of fixed header
          _silKitEntity.Logger.Log(LogLevel.Warn, $"Format Error Operation received on Tx_Data with value " +
            $"reference {vRef}. Complete binary data that caused the error: " +
            $"{operationBytes.Skip(28).ToArray()}");
          break;
        }
      case EthernetOperations.Transmit:
        {
          SendFrame(vRef, operationBytes);
          break;
        }
      case EthernetOperations.Confirm:
      case EthernetOperations.Bus_Error:
      case EthernetOperations.Configuration:
      case EthernetOperations.Wakeup:
        {
          // unsupported operation
          _silKitEntity.Logger.Log(LogLevel.Warn, $"Unsupported {operation} Operation received on Tx_Data with value " +
            $"reference {vRef}");
          break;
        }
      default:
        {
          // non existing operation
          _silKitEntity.Logger.Log(LogLevel.Warn, $"Non existing Operation received on Tx_Data with value " +
            $"reference {vRef}. Operation code received is: {operation}");
          break;
        }
    }
  }

  public void SendFrame(uint vRef, byte[] data)
  {
    IEthernetController? ethController;
    lock (_ethControllersLock)
    {
      EthControllers.TryGetValue(vRef, out ethController);
    }
    if (ethController == null)
    {
      _silKitEntity.Logger.Log(LogLevel.Error, $"Trying to send an Ethernet frame: no Ethernet controller found for value " +
        $"reference {vRef}");
      return;
    }
    var rawFrame = _dc.LsEthernetTransmitOperationToSilKitEthernetFrame(data, _silKitEntity.Logger);
    if (rawFrame == null)
    {
      // invalid operation (already logged by the converter): send nothing
      return;
    }
    ethController.SendFrame(rawFrame, (IntPtr)ethController.TransmitId);
    ethController.TransmitId++;
  }
  #endregion service creation

  #region data collection & processing
  public void FuncEthernetFrameHandler(IntPtr context, IntPtr controller, IntPtr frameEvent)
  {
    // Ethernet frames are events: keep every received frame in arrival order
    var valueRef = (uint)context;
    var ethFrameEvent = Marshal.PtrToStructure<EthernetFrameEvent>(frameEvent);
    var ethFrame = Marshal.PtrToStructure<EthernetFrame>(ethFrameEvent.ethernetFrame);
    var bytes = _dc.SilKitEthernetFrameToLsEthernetTransmitOperation(ethFrame, _silKitEntity.Logger);

    // data is processed in sim. step callback (OnSimulationStep)
    EthBuffer.Add(ethFrameEvent.timestampInNs, valueRef, bytes);
  }

  public void FuncEthernetFrameTransmitHandler(IntPtr context, IntPtr controller, IntPtr frameTransmitEvent)
  {
    var ethFrameTransmitEvent = Marshal.PtrToStructure<EthernetFrameTransmitEvent>(frameTransmitEvent);

    _silKitEntity.Logger.Log(LogLevel.Debug, (ethFrameTransmitEvent.status == EthernetTransmitStatus.Transmitted ? "ACK" : "NACK") +
      " for ethernet frame with transmitId=" + (int)ethFrameTransmitEvent.userContext +
      ", timestamp: " + ethFrameTransmitEvent.timestampInNs);
  }

  public bool HasPendingEthernetData(ulong currentTime)
  {
    return EthBuffer.HasFramesUpTo(currentTime);
  }

  public Dictionary<uint, List<byte[]>> RetrieveReceivedEthernetData(ulong currentTime)
  {
    // set all data that was received up to the current simulation time (~lastSimStep) of the FMU
    return EthBuffer.Retrieve(currentTime);
  }
  #endregion data collection & processing

}
