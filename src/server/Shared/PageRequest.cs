using Sherlock.MCP.Runtime;

namespace Sherlock.MCP.Server.Shared;

public readonly record struct PageRequest(int Offset, int PageSize, string Salt)
{
    public string? NextToken(int returnedCount, int totalCount)
    {
        var nextOffset = (long)Offset + returnedCount;
        return nextOffset < totalCount ? TokenHelper.Make((int)nextOffset, Salt) : null;
    }

    public static int ResolvePageSize(RuntimeOptions runtimeOptions, string toolName, int? maxItems, int? take = null) =>
        Math.Max(1, maxItems ?? take ?? runtimeOptions.GetMaxItemsForTool(toolName));

    public static bool TryCreate(
        RuntimeOptions runtimeOptions,
        string toolName,
        string saltSeed,
        int? maxItems,
        string? continuationToken,
        out PageRequest page,
        out string? error,
        int? skip = null,
        int? take = null)
    {
        var pageSize = ResolvePageSize(runtimeOptions, toolName, maxItems, take);
        return TryCreate(pageSize, saltSeed, continuationToken, out page, out error, skip);
    }

    public static bool TryCreate(
        int pageSize,
        string saltSeed,
        string? continuationToken,
        out PageRequest page,
        out string? error,
        int? skip = null)
    {
        var salt = TokenHelper.MakeSalt(saltSeed);
        var offset = 0;

        if (!string.IsNullOrWhiteSpace(continuationToken))
        {
            if (!TokenHelper.TryParse(continuationToken, out offset, out var parsedSalt) || parsedSalt != salt)
            {
                page = default;
                error = JsonHelpers.Error("InvalidContinuationToken", "The continuation token is invalid or expired.");
                return false;
            }
        }
        else if (skip is > 0)
        {
            offset = skip.Value;
        }

        page = new PageRequest(offset, Math.Max(1, pageSize), salt);
        error = null;
        return true;
    }
}
