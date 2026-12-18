namespace Asterly.Api.Plugins;

public sealed class ToolRefusedException(string message) : Exception(message)
{
}
