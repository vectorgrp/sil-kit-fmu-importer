// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

namespace FmuImporter.SilKit;

/// <summary>
///   Thread-safe receive buffer for bus frames (CAN, Ethernet, LIN).
///   Bus frames are events: every received frame is kept, in arrival order, even if several frames with the same
///   bus ID share the same timestamp. Frames are grouped by timestamp and value reference (Rx_Data) of the terminal.
/// </summary>
public class BusFrameBuffer
{
  private readonly object _lock = new();
  private readonly bool _ignoreTimestamps;
  private readonly SortedList<ulong /* timestamp */, Dictionary<uint /* vRef */, List<byte[]>>> _buffer = new();

  /// <param name="ignoreTimestamps">
  ///   True in unsynchronized mode: frame timestamps are ignored, every retrieval returns all buffered frames.
  /// </param>
  public BusFrameBuffer(bool ignoreTimestamps = false)
  {
    _ignoreTimestamps = ignoreTimestamps;
  }

  public void Add(ulong timeStamp, uint vRef, byte[] frame)
  {
    if (_ignoreTimestamps)
    {
      timeStamp = 0;
    }

    lock (_lock)
    {
      if (!_buffer.TryGetValue(timeStamp, out var refDict))
      {
        refDict = new Dictionary<uint, List<byte[]>>();
        _buffer.Add(timeStamp, refDict);
      }

      if (!refDict.TryGetValue(vRef, out var frames))
      {
        frames = new List<byte[]>();
        refDict[vRef] = frames;
      }

      frames.Add(frame);
    }
  }

  /// <summary>
  ///   Returns true if at least one frame with a timestamp up to <paramref name="currentTime" /> (any frame if
  ///   timestamps are ignored) is buffered. The buffer is not modified.
  /// </summary>
  public bool HasFramesUpTo(ulong currentTime)
  {
    lock (_lock)
    {
      foreach (var (timeStamp, refDict) in _buffer)
      {
        if (!_ignoreTimestamps && timeStamp > currentTime)
        {
          return false;
        }

        if (refDict.Values.Any(frames => frames.Count > 0))
        {
          return true;
        }
      }
    }

    return false;
  }

  /// <summary>
  ///   Removes and returns all frames with a timestamp up to <paramref name="currentTime" /> (all frames if
  ///   timestamps are ignored), per value reference, ordered by timestamp and then by arrival.
  /// </summary>
  public Dictionary<uint, List<byte[]>> Retrieve(ulong currentTime)
  {
    var removeCounter = 0;
    var valueUpdates = new Dictionary<uint, List<byte[]>>();
    lock (_lock)
    {
      foreach (var (timeStamp, refDict) in _buffer)
      {
        if (!_ignoreTimestamps && timeStamp > currentTime)
        {
          // no need to iterate future events
          break;
        }

        foreach (var (vRef, frames) in refDict)
        {
          if (!valueUpdates.TryGetValue(vRef, out var list))
          {
            list = new List<byte[]>();
            valueUpdates[vRef] = list;
          }

          list.AddRange(frames);
        }

        removeCounter++;
      }

      // remove all processed entries from the buffer
      while (removeCounter-- > 0)
      {
        _buffer.RemoveAt(0);
      }
    }

    return valueUpdates;
  }
}
