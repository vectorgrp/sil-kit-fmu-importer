// SPDX-License-Identifier: MIT
// Copyright (c) Vector Informatik GmbH. All rights reserved.

namespace FmuImporter;

/// <summary>
///   Thrown by the FmuImporter constructor if a stop was requested while the FMU was loading.
///   The FMU is already terminated and freed when it is thrown.
/// </summary>
public class StopRequestedException : Exception
{
  public StopRequestedException() : base("A stop was requested while the FMU was loading.")
  {
  }
}
