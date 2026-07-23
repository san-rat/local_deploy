public static class TaskValidation
{
    public static readonly IReadOnlyCollection<string> AllowedStatuses =
    [
        "Pending",
        "In Progress",
        "Completed",
        "Blocked"
    ];

    public static readonly IReadOnlyCollection<string> AllowedPriorities =
    [
        "Low",
        "Medium",
        "High",
        "Critical"
    ];

    public static List<string> ValidateCreate(string? title, string? description, string? status, string? priority)
    {
        var errors = new List<string>();

        ValidateRequiredTitle(title, errors);
        ValidateDescriptionLength(description, errors);
        ValidateAllowedValue("Status", status, AllowedStatuses, errors);
        ValidateAllowedValue("Priority", priority, AllowedPriorities, errors);

        return errors;
    }

    public static List<string> ValidateUpdate(string? title, string? description, string? status, string? priority)
    {
        var errors = new List<string>();

        if (title is null && description is null && status is null && priority is null)
        {
            errors.Add("At least one field must be provided.");
            return errors;
        }

        if (title is not null)
        {
            ValidateOptionalTitle(title, errors);
        }

        ValidateDescriptionLength(description, errors);
        ValidateAllowedValue("Status", status, AllowedStatuses, errors);
        ValidateAllowedValue("Priority", priority, AllowedPriorities, errors);

        return errors;
    }

    private static void ValidateRequiredTitle(string? title, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            errors.Add("Title is required.");
            return;
        }

        ValidateTitleLength(title, errors);
    }

    private static void ValidateOptionalTitle(string title, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            errors.Add("Title cannot be empty when provided.");
            return;
        }

        ValidateTitleLength(title, errors);
    }

    private static void ValidateTitleLength(string title, List<string> errors)
    {
        if (title.Trim().Length > 150)
        {
            errors.Add("Title must be 150 characters or fewer.");
        }
    }

    private static void ValidateDescriptionLength(string? description, List<string> errors)
    {
        if (description is not null && description.Trim().Length > 2000)
        {
            errors.Add("Description must be 2000 characters or fewer.");
        }
    }

    private static void ValidateAllowedValue(
        string fieldName,
        string? value,
        IReadOnlyCollection<string> allowedValues,
        List<string> errors
    )
    {
        if (value is null)
        {
            return;
        }

        var trimmedValue = value.Trim();

        if (string.IsNullOrWhiteSpace(trimmedValue) || !allowedValues.Contains(trimmedValue))
        {
            errors.Add($"{fieldName} must be one of: {string.Join(", ", allowedValues)}.");
        }
    }
}
