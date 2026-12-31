namespace STS2Mobile.Steam;

// Steam branches the launcher can install. The names are Steam's own identifiers.
public static class GameBranch
{
    public const string Public = "public";
    public const string Beta = "public-beta";

    public static string DisplayName(string branch) =>
        branch switch
        {
            Public => "Public",
            Beta => "Beta",
            _ => branch,
        };
}
