using System.Globalization;

namespace DailyEMICollectionManager;

internal sealed record FieldDefinition(long Id, string Scope, string Label, string Kind, long? Parent, bool Required,
    long Order, bool Active)
{
    public bool IsPicklist => Kind is "Picklist" or "Dependent Picklist";
}
internal sealed record FieldOption(long Id, long Field, string Label, long? Parent, bool Active);
internal sealed record FieldValue(string? Text = null, long? Option = null);

internal sealed partial class DataStore
{
    public static IReadOnlyList<string> FieldScopes { get; } = Array.AsReadOnly<string>(
        ["Customer", "Finance account", "Daily Collection", "Overdue", "Payment history", "All Customer Report", "Administration", "Profile Settings", "Backup & Restore"]);

    public static string RecordKey(long id) => id.ToString(CultureInfo.InvariantCulture);

    public List<FieldDefinition> Definitions(string scope) => Read("""
        SELECT id,scope,label,kind,parent_id,required,display_order,active FROM field_definitions
        WHERE scope=? ORDER BY display_order,id
        """, scope).Select(r => new FieldDefinition((long)r[0]!, (string)r[1]!, (string)r[2]!, (string)r[3]!,
            (long?)r[4], (long)r[5]! != 0, (long)r[6]!, (long)r[7]! != 0)).ToList();

    public List<FieldOption> FieldOptions(long field) => Read("""
        SELECT id,field_id,label,parent_option_id,active FROM field_options WHERE field_id=? ORDER BY label,id
        """, field).Select(r => new FieldOption((long)r[0]!, (long)r[1]!, (string)r[2]!, (long?)r[3], (long)r[4]! != 0)).ToList();

    private const string EntityFilter = """
        ((?1='Customer' AND customer_id=?2) OR (?1='Finance account' AND account_id=?2))
        """;

    public Dictionary<long, FieldValue> Values(string scope, long entity) => Values(scope, RecordKey(entity));

    public Dictionary<long, FieldValue> Values(string scope, string key)
    {
        ValidateFieldAccess(scope, key);
        var rows = IsCoreField(scope)
            ? Read("SELECT field_id,value,option_id FROM field_values WHERE " + EntityFilter, scope, key)
            : Read("""
                SELECT v.field_id,v.value,v.option_id FROM module_field_values v
                JOIN field_definitions f ON f.id=v.field_id WHERE f.scope=? AND v.record_key=?
                """, scope, key);
        return rows.ToDictionary(r => (long)r[0]!, r => new FieldValue((string?)r[1], (long?)r[2]));
    }

    public void DefineField(long? id, string scope, string label, string kind, long? parent, bool required, long order, bool active)
    {
        RequireAdmin();
        label = Required(label, "Field name");
        if (id is null && ((parent is null) != (kind != "Dependent Picklist") ||
            parent is not null && !Definitions(scope).Any(f => f.Id == parent && f.IsPicklist && f.Active)))
            throw new InvalidOperationException("Choose an active parent picklist on the same form.");
        Write(id is null ? "Custom field added" : "Custom field updated", label, () =>
        {
            if (id is null)
                Db.Run("INSERT INTO field_definitions(scope,label,kind,parent_id,required,display_order,active) VALUES(?,?,?,?,?,?,?)",
                    scope, label, kind, parent, required ? 1 : 0, order, active ? 1 : 0);
            else
                Db.Run("UPDATE field_definitions SET label=?,required=?,display_order=?,active=? WHERE id=?",
                    label, required ? 1 : 0, order, active ? 1 : 0, id);
        });
    }

    public void DefineOption(long? id, long field, string label, long? parent, bool active)
    {
        RequireAdmin();
        label = Required(label, "Option label");
        var definition = Read("SELECT kind,parent_id FROM field_definitions WHERE id=?", field).Single();
        var parentField = parent is null ? null : Db.Scalar("SELECT field_id FROM field_options WHERE id=?", parent);
        if (!Equals(definition[1], parentField) || (parent is not null && parentField is null)
            || definition[0] is not ("Picklist" or "Dependent Picklist"))
            throw new InvalidOperationException("Choose the required parent picklist option.");
        Write(id is null ? "Picklist option added" : "Picklist option updated", label, () =>
        {
            if (id is null)
                Db.Run("INSERT INTO field_options(field_id,label,parent_option_id,active) VALUES(?,?,?,?)", field, label, parent, active ? 1 : 0);
            else
                Db.Run("UPDATE field_options SET label=?,active=? WHERE id=? AND field_id=?", label, active ? 1 : 0, id, field);
        });
    }

    public void UpdateFields(string scope, long entity, IReadOnlyDictionary<long, FieldValue> values) =>
        UpdateFields(scope, RecordKey(entity), values);

    public void UpdateFields(string scope, string key, IReadOnlyDictionary<long, FieldValue> values) =>
        Write("Custom field updated", $"{scope} · {key}", () => SaveFields(scope, key, values));

    private void SaveFields(string scope, long entity, IReadOnlyDictionary<long, FieldValue> supplied, bool creating = false) =>
        SaveFields(scope, RecordKey(entity), supplied, creating);

    private void SaveFields(string scope, string key, IReadOnlyDictionary<long, FieldValue> supplied, bool creating = false)
    {
        ValidateFieldAccess(scope, key);
        var old = creating ? new Dictionary<long, FieldValue>() : Values(scope, key);
        var resolved = new Dictionary<long, FieldValue>();
        foreach (var field in Definitions(scope).OrderBy(f => f.Id))
        {
            old.TryGetValue(field.Id, out var previous);
            var input = field.Active && supplied.TryGetValue(field.Id, out var suppliedValue) ? suppliedValue : previous;
            var value = new FieldValue();
            if (field.IsPicklist && input?.Option is long optionId)
            {
                var selected = FieldOptions(field.Id).SingleOrDefault(o => o.Id == optionId);
                var parent = field.Parent is long parentId ? resolved.GetValueOrDefault(parentId)?.Option : null;
                bool matches = selected is not null && (selected.Active || previous?.Option == optionId)
                    && selected.Parent == parent && (field.Parent is null || parent is not null);
                if (matches) value = new FieldValue(Option: optionId);
                else if (previous?.Option != optionId)
                    throw new InvalidOperationException("Choose a valid option for the customer's parent picklist value.");
            }
            else if (!field.IsPicklist && !string.IsNullOrWhiteSpace(input?.Text))
                value = new FieldValue(ValidatedFieldText(field, input.Text.Trim()));

            if (field.Active && field.Required && value.Text is null && value.Option is null)
                throw new FieldInputException("Fill in the required field {0}.", field.Label);
            resolved[field.Id] = value;
            if (value == previous || (previous is null && value.Text is null && value.Option is null)) continue;
            WriteFieldValue(scope, key, field.Id, value);
        }
    }

    private static bool IsCoreField(string scope) => scope is "Customer" or "Finance account";

    private void ValidateFieldAccess(string scope, string key)
    {
        var user = RequireUser();
        if (scope is "Administration" or "All Customer Report" or "Backup & Restore") RequireAdmin();
        if (scope == "Profile Settings" && key != RecordKey(user.Id))
            throw new InvalidOperationException("Open your own profile to edit these fields.");
    }

    private void WriteFieldValue(string scope, string key, long field, FieldValue value)
    {
        bool hasValue = value.Text is not null || value.Option is not null;
        if (IsCoreField(scope))
        {
            Db.Run("DELETE FROM field_values WHERE " + EntityFilter + " AND field_id=?3", scope, key, field);
            if (hasValue)
                Db.Run("INSERT INTO field_values(field_id,customer_id,account_id,value,option_id) VALUES(?,?,?,?,?)",
                    field, scope == "Customer" ? key : null, scope == "Finance account" ? key : null, value.Text, value.Option);
        }
        else if (hasValue)
            Db.Run("INSERT OR REPLACE INTO module_field_values(field_id,record_key,value,option_id) VALUES(?,?,?,?)",
                field, key, value.Text, value.Option);
        else
            Db.Run("DELETE FROM module_field_values WHERE field_id=? AND record_key=?", field, key);
    }

    private static string ValidatedFieldText(FieldDefinition field, string text)
    {
        if (field.Kind == "Text") return text;
        text = NormalizeDigits(text);
        if (field.Kind == "Integer" && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long number))
            return number.ToString(CultureInfo.InvariantCulture);
        if (field.Kind != "Integer" && decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal amount) && (field.Kind != "Percentage" || amount is >= 0 and <= 100))
            return amount.ToString(CultureInfo.InvariantCulture);
        throw new FieldInputException(field.Kind switch
        {
            "Integer" => "Enter a whole number for {0}.",
            "Percentage" => "Enter a percentage from 0 to 100 for {0}.",
            _ => "Enter a decimal number for {0}."
        }, field.Label);
    }

    public static string NormalizeDigits(string value) => new(value.Select(c =>
        char.IsDigit(c) ? (char)('0' + char.GetNumericValue(c)) : c).ToArray());

    public void AddField(string name, string kind, long? parent) =>
        DefineField(null, "Customer", name, parent is null ? kind : "Dependent Picklist", parent, false, 0, true);

    public void AddOption(long field, string label, long? parent) => DefineOption(null, field, label, parent, true);

    public void SetCustomValue(long customer, long field, string? value, long? option) =>
        UpdateFields("Customer", customer, new Dictionary<long, FieldValue> { [field] = new(value, option) });
}

internal sealed class FieldInputException(string format, string label) : InvalidOperationException(format)
{
    public string Label { get; } = label;
}
