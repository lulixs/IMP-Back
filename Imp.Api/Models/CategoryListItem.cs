namespace Imp.Api.Models;

// One category in GET /api/categories (docs/api/categories.md): its id, name, and symbol, plus how many boxes use it.
public class CategoryListItem {
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Symbol { get; set; }
    public int ActiveBoxCount { get; set; }
    public int DeletedBoxCount { get; set; }
    // Builds the nested shape from one flat row of the category query.
    public static CategoryListItem FromRow(CategorySummary row) {
        return new CategoryListItem {
            Id = row.Id,
            Name = row.Name,
            Symbol = row.Symbol
        };
    }
}


