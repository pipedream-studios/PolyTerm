namespace PolyTerm.App.McpBridge;

/// <summary>
/// The client cancelled the call, and whatever that takes has been done, such as sending Ctrl+C. The message says
/// what, for the client.
/// </summary>
internal sealed class CallCancelledException(string message) : OperationCanceledException(message);
