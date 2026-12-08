// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Interop;

/// <summary>A source that claims a format and does not parse as it.</summary>
public sealed class InteropFormatException : Exception
{
    /// <summary>Creates the exception with the default message.</summary>
    public InteropFormatException() { }

    /// <summary>Creates the exception with a message that says where the source breaks the format.</summary>
    /// <param name="message">The message shown to the user.</param>
    public InteropFormatException(string message) : base(message) { }

    /// <summary>Creates the exception with a message that says where the source breaks the format, wrapping the error that caused it.</summary>
    /// <param name="message">The message shown to the user.</param>
    /// <param name="inner">The underlying error.</param>
    public InteropFormatException(string message, Exception inner) : base(message, inner) { }
}
