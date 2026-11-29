namespace Imp.Api.Models;

public abstract class CategoryFields {
    public string? Name { get; set; }
    public string? Symbol { get; set; }
}

// POST /api/categories
public class NewCategoryRequest : CategoryFields;

// PUT /api/categories
public class EditCategoryRequest : CategoryFields;