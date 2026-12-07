// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

using FmuImporter.SilKit;

namespace FmuImporter.Tests;

// Receive buffer of the CAN / Ethernet / LIN managers: bus frames are events and must never be merged.
[TestFixture]
public class BusFrameBufferTests
{
  private const uint RxRef = 3;
  private const uint OtherRxRef = 7;

  [Test]
  public void SameTimestamp_AllFramesKeptInArrivalOrder()
  {
    var buffer = new BusFrameBuffer();
    // two frames with the same bus ID (same first byte) and the same timestamp, but different payloads
    buffer.Add(1_000_000, RxRef, new byte[] { 0x3A, 1 });
    buffer.Add(1_000_000, RxRef, new byte[] { 0x3A, 2 });
    buffer.Add(1_000_000, RxRef, new byte[] { 0x3B, 3 });

    var result = buffer.Retrieve(1_000_000);

    Assert.That(result[RxRef], Has.Count.EqualTo(3));
    Assert.That(result[RxRef][0], Is.EqualTo(new byte[] { 0x3A, 1 }));
    Assert.That(result[RxRef][1], Is.EqualTo(new byte[] { 0x3A, 2 }));
    Assert.That(result[RxRef][2], Is.EqualTo(new byte[] { 0x3B, 3 }));
  }

  [Test]
  public void SeveralPendingTimestamps_FramesOfAllTimestampsKeptInTimeOrder()
  {
    var buffer = new BusFrameBuffer();
    buffer.Add(2_000_000, RxRef, new byte[] { 2 });
    buffer.Add(1_000_000, RxRef, new byte[] { 1 });
    buffer.Add(1_000_000, OtherRxRef, new byte[] { 10 });

    var result = buffer.Retrieve(2_000_000);

    Assert.That(result[RxRef], Has.Count.EqualTo(2));
    Assert.That(result[RxRef][0], Is.EqualTo(new byte[] { 1 }));
    Assert.That(result[RxRef][1], Is.EqualTo(new byte[] { 2 }));
    Assert.That(result[OtherRxRef], Has.Count.EqualTo(1));
  }

  [Test]
  public void FutureFrames_StayInBufferUntilTheirTime()
  {
    var buffer = new BusFrameBuffer();
    buffer.Add(1_000_000, RxRef, new byte[] { 1 });
    buffer.Add(3_000_000, RxRef, new byte[] { 3 });

    var first = buffer.Retrieve(2_000_000);
    Assert.That(first[RxRef], Has.Count.EqualTo(1));
    Assert.That(first[RxRef][0], Is.EqualTo(new byte[] { 1 }));

    // already retrieved frames are not delivered twice
    var second = buffer.Retrieve(3_000_000);
    Assert.That(second[RxRef], Has.Count.EqualTo(1));
    Assert.That(second[RxRef][0], Is.EqualTo(new byte[] { 3 }));

    Assert.That(buffer.Retrieve(10_000_000), Is.Empty);
  }

  [Test]
  public void IgnoreTime_SameIdFramesAcrossStepsAllKept()
  {
    // unsynchronized mode: all frames use timestamp 0 until the buffer is read
    var buffer = new BusFrameBuffer(ignoreTimestamps: true);
    buffer.Add(1_000_000, RxRef, new byte[] { 0x3A, 1 });
    buffer.Add(1_000_000, RxRef, new byte[] { 0x3A, 2 });
    buffer.Add(5_000_000, RxRef, new byte[] { 0x3A, 3 });

    // the current time does not matter: all frames are returned, in arrival order
    var result = buffer.Retrieve(0);

    Assert.That(result[RxRef], Has.Count.EqualTo(3));
    Assert.That(result[RxRef][0], Is.EqualTo(new byte[] { 0x3A, 1 }));
    Assert.That(result[RxRef][1], Is.EqualTo(new byte[] { 0x3A, 2 }));
    Assert.That(result[RxRef][2], Is.EqualTo(new byte[] { 0x3A, 3 }));
    Assert.That(buffer.Retrieve(0), Is.Empty);
  }

  [Test]
  public void ManagersWithoutBusTerminals_RetrieveReturnsNothing()
  {
    // FmuImporter creates these managers with their default constructor (no SIL Kit entity) when the FMU has no
    // terminal of that kind, and still retrieves their data in every simulation step
    Assert.That(new SilKitCanManager().RetrieveReceivedCanData(1_000_000), Is.Empty);
    Assert.That(new SilKitEthernetManager().RetrieveReceivedEthernetData(1_000_000), Is.Empty);
    Assert.That(new SilKitLinManager().RetrieveReceivedLinData(1_000_000), Is.Empty);
  }
}
