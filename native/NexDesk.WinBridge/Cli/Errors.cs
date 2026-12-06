using System;

namespace NexDesk.WinBridge.Cli
{
    /// <summary>Invalid command line / invalid argument. Exits with code 2 and code "invalid_arguments".</summary>
    internal sealed class UsageException : Exception
    {
        public UsageException(string message)
            : base(message)
        {
        }
    }

    /// <summary>A runtime failure that still has a stable machine-readable code for the caller.</summary>
    internal sealed class BridgeException : Exception
    {
        public string Code { get; }

        public BridgeException(string message, string code)
            : base(message)
        {
            Code = code;
        }

        public BridgeException(string message, string code, Exception? innerException)
            : base(message, innerException)
        {
            Code = code;
        }
    }
}
