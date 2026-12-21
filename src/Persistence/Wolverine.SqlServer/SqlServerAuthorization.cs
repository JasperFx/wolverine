using Microsoft.Data.SqlClient;

namespace Wolverine.SqlServer;

/// <summary>
/// GH-6803. A SQL Server error that says the login may not do what was asked, as opposed to a transient failure
/// </summary>
internal static class SqlServerAuthorization
{
    // 229/230: permission denied on an object or column; 262: permission denied in the database; 297: the user
    // does not have permission to perform the action; 300: a permission was denied; 916: the server principal
    // cannot access the database; 18456: login failed
    private static readonly int[] PermissionErrors = [229, 230, 262, 297, 300, 916, 18456];

    public static bool IsNotAuthorized(Exception e)
    {
        for (var inner = e; inner != null; inner = inner.InnerException)
        {
            if (inner is SqlException sql && PermissionErrors.Contains(sql.Number))
            {
                return true;
            }
        }

        return false;
    }
}
