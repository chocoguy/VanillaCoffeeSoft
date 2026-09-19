namespace Api.Helpers;

public enum TitleMatchConfidence
{
    None = 0,
    Weak = 1,
    Strong = 2,
    Exact = 3
}

//Basically optimizes search queries, more likely to get what you search for
public static class TitleMatching
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        return new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }
    
    public static List<string> Tokenize(string? value)
    {
        var tokens = new List<string>();

        if (string.IsNullOrWhiteSpace(value))
            return tokens;

        var current = new System.Text.StringBuilder();

        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }
    
    public static TitleMatchConfidence Score(string query, IEnumerable<string?> titleForms)
    {
        var normalizedQuery = Normalize(query);

        if (normalizedQuery.Length == 0)
            return TitleMatchConfidence.None;

        var queryTokens = Tokenize(query);
        var best = TitleMatchConfidence.None;

        foreach (var form in titleForms)
        {
            var confidence = ScoreOne(normalizedQuery, queryTokens, form);

            if (confidence > best)
                best = confidence;

            if (best == TitleMatchConfidence.Exact)
                break;
        }

        return best;
    }

    private static TitleMatchConfidence ScoreOne(string normalizedQuery, List<string> queryTokens, string? form)
    {
        var normalizedForm = Normalize(form);

        if (normalizedForm.Length == 0)
            return TitleMatchConfidence.None;

        if (normalizedForm == normalizedQuery)
            return TitleMatchConfidence.Exact;

        //Every word asked for appears in the title
        //Normal people type "Madoka Magica" instead of "Mahou Shoujo Madoka Magica"
        if (queryTokens.Count > 0)
        {
            var formTokens = Tokenize(form);

            if (formTokens.Count > 0 && queryTokens.All(formTokens.Contains))
                return TitleMatchConfidence.Strong;
        }
        
        if (normalizedForm.Contains(normalizedQuery, StringComparison.Ordinal))
            return TitleMatchConfidence.Weak;

        return TitleMatchConfidence.None;
    }
}
