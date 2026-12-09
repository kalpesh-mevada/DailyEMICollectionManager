using System.Windows.Automation;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace DailyEMICollectionManager;

public partial class MainWindow
{
    private void ShowCustomers(DockPanel panel)
    {
        DataGrid? list = null;
        Toolbar(panel, Button("Add customer", AddCustomer, true), Button("Edit customer", () => CustomerForm(SelectedId(list!))),
            Button("Custom fields", () => EditModuleFields("Customer", DataStore.RecordKey(SelectedId(list!)))));
        list = PlaceGrid(panel, Store.Read("SELECT id,name,phone,address,notes FROM customers ORDER BY name,id"),
            ["ID", "Customer", "Mobile number", "Address", "Notes"], [], "No customers yet.");
    }

    private void AddCustomer() => CustomerForm(null);

    private void CustomerForm(long? id)
    {
        var row = id is null ? new object?[] { "", "", "", "" } :
            Store.Read("SELECT name,phone,address,notes FROM customers WHERE id=?", id).Single();
        var form = Form(id is null ? "Add customer" : "Edit customer", 550);
        var name = Field(form.Body, "Customer name", new TextBox { Text = (string)row[0]!, MaxLength = 150 });
        var phone = Field(form.Body, "Mobile number", new TextBox { Text = (string)row[1]!, MaxLength = 50 });
        var address = Field(form.Body, "Address", new TextBox { Text = (string)row[2]!, MaxLength = 400, TextWrapping = TextWrapping.Wrap });
        var notes = Field(form.Body, "Notes (optional)", new TextBox { Text = (string)row[3]!, MaxLength = 1000, TextWrapping = TextWrapping.Wrap });
        var fields = FieldEditors(form.Body, "Customer", id is long customerId ? DataStore.RecordKey(customerId) : null);
        Submit(form, "Save customer", () =>
        {
            if (id is long customer) Store.UpdateCustomer(customer, name.Text, phone.Text, address.Text, notes.Text, fields());
            else Store.AddCustomer(name.Text, phone.Text, address.Text, notes.Text, fields());
        });
    }

    private void ShowAccounts(DockPanel panel)
    {
        DataGrid? list = null;
        Toolbar(panel, Button("Set Up EMI Account", AddAccount, true),
            Button("EMI schedule", () => ShowSchedule(Selected(list!, "Account"))),
            Button("Change Daily EMI", () => ChangeDailyEmi(SelectedId(list!))),
            Button("Custom fields", () => EditModuleFields("Finance account", DataStore.RecordKey(SelectedId(list!)))),
            Button("Record Payment", () => PaymentForm(Store.CollectionAccounts(Today).Single(a => a.Id == SelectedId(list!)))));
        var accounts = Store.Read("""
            SELECT a.id,a.reference,c.name,a.disbursed_on,a.first_due,
                COALESCE(a.daily_emi,(SELECT MAX(i.amount) FROM installments i WHERE i.account_id=a.id)),a.total,
                COALESCE(a.daily_emi_effective,a.first_due),a.frequency
            FROM accounts a JOIN customers c ON c.id=a.customer_id ORDER BY a.reference
            """);
        var balances = Store.CollectionAccounts(Today).ToDictionary(a => a.Id);
        list = PlaceGrid(panel, accounts.Select(row =>
        {
            long balance = balances[(long)row[0]!].Outstanding;
            return row.Take(8).Concat([(long)row[6]! - balance, balance, balance == 0 ? "Closed" : "Open", T((string)row[8]!)]).ToArray();
        }).ToList(), ["ID", "Account", "Customer", "Disbursement date", "First due", "Daily EMI", "Amount given", "EMI effective from",
            "Received", "Outstanding", "Status", "Installment type"], [5, 6, 8, 9], "No finance accounts yet.");
    }

    private void AddAccount()
    {
        var customers = CustomerChoices();
        if (customers.Count == 0) throw new InvalidOperationException("Add a customer before opening a finance account.");
        var form = Form("Set Up EMI Account", 550);
        var customer = Field(form.Body, "Customer", Choices(customers));
        Field(form.Body, "Account number", new TextBox { Text = T("Assigned automatically when you save"), IsReadOnly = true });
        var amount = Field(form.Body, CurrencyLabel("Amount given"), new TextBox());
        var disbursed = Field(form.Body, "Disbursement date", BusinessDatePicker(Today));
        var date = Field(form.Body, "First due date", BusinessDatePicker(Today, allowFuture: true));
        var kinds = new[] { DataStore.Daily, DataStore.Monthly };
        var frequency = Field(form.Body, "Installment type", new ComboBox { ItemsSource = kinds.Select(T).ToArray(), SelectedIndex = 0 });
        var emi = Field(form.Body, CurrencyLabel("Daily EMI"), new TextBox());
        var hint = Text("The app suggests 1%. You can enter a different daily EMI.", 13, Muted, 5);
        form.Body.Children.Add(hint);
        var fields = FieldEditors(form.Body, "Finance account", null);
        bool suggesting = false;
        bool edited = false;
        bool Monthly() => frequency.SelectedIndex == 1;
        frequency.SelectionChanged += (_, _) =>
        {
            var label = CurrencyLabel(Monthly() ? "Monthly EMI" : "Daily EMI");
            ((TextBlock)form.Body.Children[form.Body.Children.IndexOf(emi) - 1]).Text = label;
            AutomationProperties.SetName(emi, label);
            hint.Text = T(Monthly() ? "Monthly installments fall due on the same day each month. Enter the EMI for each month." : "The app suggests 1%. You can enter a different daily EMI.");
            edited = false;
            Suggest();
        };
        amount.TextChanged += (_, _) => Suggest();
        emi.TextChanged += (_, _) => { if (!suggesting) edited = emi.Text.Length > 0; };
        Actions(form.Body).Children.Add(Button("Preview Schedule", () =>
        {
            var lines = DataStore.Preview(currency.ParseInput(amount.Text), currency.ParseInput(emi.Text), PickerDate(date), kinds[frequency.SelectedIndex]);
            ShowEmiPreview(form.Window, lines);
        }, owner: form.Window));
        Submit(form, "Save EMI Account", () => Store.OpenFinance(Chosen(customer), null, currency.ParseInput(amount.Text), currency.ParseInput(emi.Text),
            PickerDate(disbursed), PickerDate(date), fields(), kinds[frequency.SelectedIndex]));

        void Suggest()
        {
            if (edited) return;
            suggesting = true;
            try
            {
                if (Monthly()) emi.Clear();
                else emi.Text = currency.FormatInput(DataStore.SuggestedEmi(currency.ParseInput(amount.Text)));
            }
            catch (InvalidOperationException) { emi.Clear(); }
            finally { suggesting = false; }
        }
    }

    private void ChangeDailyEmi(long id)
    {
        var account = Store.Read("""
            SELECT reference,first_due,COALESCE(daily_emi,(SELECT MAX(amount) FROM installments WHERE account_id=a.id)),frequency
            FROM accounts a WHERE id=?
            """, id).Single();
        var first = DateOnly.ParseExact((string)account[1]!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var start = first > Today ? first : Today;
        var form = Form("Change Daily EMI", 550);
        form.Body.Children.Add(RawText((string)account[0]!, 15, Ink, 8, true));
        form.Body.Children.Add(Text("Past instalments and instalments with payments keep their original amounts. The new EMI starts on the first available date.", 14, Muted, 10));
        var emi = Field(form.Body, CurrencyLabel(Equals(account[3], DataStore.Monthly) ? "Monthly EMI" : "Daily EMI"), new TextBox { Text = currency.FormatInput((long)account[2]!) });
        var effective = Field(form.Body, "Requested start date", BusinessDatePicker(start, allowFuture: true));
        effective.DisplayDateStart = start.ToDateTime(TimeOnly.MinValue);
        Actions(form.Body).Children.Add(Button("Preview Schedule", () =>
        {
            var plan = Store.PreviewEmiChange(id, currency.ParseInput(emi.Text), PickerDate(effective), Today);
            ShowEmiPreview(form.Window, plan.Schedule, Format("New EMI starts on {0} · {1} existing instalments kept",
                DataStore.Iso(plan.Starts), plan.PreservedCount));
        }, owner: form.Window));
        Submit(form, "Save Daily EMI", () => Store.ChangeDailyEmi(id, currency.ParseInput(emi.Text), PickerDate(effective), Today));
    }

    private void ShowEmiPreview(Window owner, List<EmiLine> lines, string? change = null)
    {
        var preview = Form("Preview Schedule", 620, owner);
        if (change is not null) preview.Body.Children.Add(RawText(change, 14, Ink, 10));
        preview.Body.Children.Add(RawText(Format("{0} instalments · Total {1}", lines.Count,
            currency.Format(lines.Sum(line => line.Amount))), 15, Muted, 10));
        preview.Body.Children.Add(Table(lines.Select(line => new object?[] { DataStore.Iso(line.Due), line.Amount }).ToList(),
            ["Due date", "Amount"], [1], 380).View);
        Actions(preview.Body).Children.Add(Button("Done", preview.Window.Close, true, preview.Window));
        preview.Window.ShowDialog();
    }

    private List<Choice> CustomerChoices() => ToChoices(Store.Read("SELECT id,name || ' · #' || id FROM customers ORDER BY name,id"));

    private CheckBox Check(Panel panel, string label, bool value)
    {
        var box = new CheckBox { Content = T(label), IsChecked = value, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(box);
        return box;
    }

    private Func<Dictionary<long, FieldValue>> FieldEditors(Panel panel, string scope, string? key)
    {
        var saved = key is null ? new Dictionary<long, FieldValue>() : Store.Values(scope, key);
        var fields = Store.Definitions(scope).Where(field => field.Active || saved.ContainsKey(field.Id)).ToList();
        var text = new Dictionary<long, TextBox>();
        var picks = new Dictionary<long, ComboBox>();
        var options = new Dictionary<long, List<FieldOption>>();
        foreach (var field in fields)
        {
            string label = field.Label + (field.Required && field.Active ? " *" : "");
            if (field.IsPicklist)
            {
                options[field.Id] = Store.FieldOptions(field.Id);
                picks[field.Id] = Field(panel, label, Choices([]));
                picks[field.Id].IsEnabled = field.Active;
            }
            else
                text[field.Id] = Field(panel, label, new TextBox { IsReadOnly = !field.Active, MaxLength = 1000,
                    Text = saved.GetValueOrDefault(field.Id)?.Text ?? "" });
        }
        bool refreshing = false;
        RefreshPicks(saved.ToDictionary(entry => entry.Key, entry => entry.Value.Option));
        foreach (var box in picks.Values)
            box.SelectionChanged += (_, _) =>
            {
                if (!refreshing) RefreshPicks(picks.ToDictionary(entry => entry.Key, entry => ChoiceId(entry.Value)));
            };
        return () => text.ToDictionary(pair => pair.Key, pair => new FieldValue(Text: pair.Value.Text))
            .Concat(picks.Select(pair => new KeyValuePair<long, FieldValue>(pair.Key, new FieldValue(Option: ChoiceId(pair.Value)))))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        void RefreshPicks(Dictionary<long, long?> selected)
        {
            refreshing = true;
            try
            {
                foreach (var field in fields.Where(field => field.IsPicklist).OrderBy(field => field.Id))
                {
                    long? wanted = selected.GetValueOrDefault(field.Id);
                    long? parent = field.Parent is long parentId && picks.TryGetValue(parentId, out var parentPick) ? ChoiceId(parentPick) : null;
                    var choices = new List<Choice> { new(null, T("No value")) };
                    if (field.Parent is null || parent is not null)
                        choices.AddRange(options[field.Id].Where(option => option.Parent == parent && (option.Active || option.Id == wanted))
                            .Select(option => new Choice(option.Id, option.Active ? option.Label : Format("{0} (inactive)", option.Label))));
                    picks[field.Id].ItemsSource = choices;
                    picks[field.Id].SelectedItem = choices.FirstOrDefault(choice => choice.Id == wanted) ?? choices[0];
                }
            }
            finally { refreshing = false; }
        }
    }

    private void EditModuleFields(string scope, string key)
    {
        var form = Form(Format("Custom fields · {0}", T(scope)), 550);
        var fields = FieldEditors(form.Body, scope, key);
        if (form.Body.Children.Count == 1)
            form.Body.Children.Add(Text("No custom fields have been configured.", 14, Muted, 10));
        Submit(form, "Save", () => Store.UpdateFields(scope, key, fields()));
    }

    private void ManageFields() => ManageFields("Customer", this);

    private void ManageFields(string initialScope, Window owner)
    {
        Store.RequireAdmin();
        var form = Form("Custom field settings", 740, owner);
        var scopes = DataStore.FieldScopes.ToArray();
        var scope = Field(form.Body, "Form", new ComboBox { ItemsSource = scopes.Select(T).ToArray(),
            SelectedIndex = Array.IndexOf(scopes, initialScope) });
        var buttons = Actions(form.Body);
        var content = new ContentControl { Margin = new Thickness(0, 10, 0, 0) };
        DataGrid? grid = null;
        form.Body.Children.Add(content);
        string Scope() => scopes[scope.SelectedIndex];
        FieldDefinition SelectedField() => Store.Definitions(Scope()).Single(field => field.Id == SelectedId(grid!));
        buttons.Children.Add(Button("Add custom field", () => { EditField(Scope(), null, form.Window); Refresh(); }, true, form.Window));
        buttons.Children.Add(Button("Edit custom field", () => { EditField(Scope(), SelectedField(), form.Window); Refresh(); }, owner: form.Window));
        buttons.Children.Add(Button("Picklist options", () => ManageOptions(SelectedField(), form.Window), owner: form.Window));
        scope.SelectionChanged += (_, _) => Refresh();
        Refresh();
        form.Window.ShowDialog();

        void Refresh()
        {
            var table = Table(Store.Definitions(Scope()).Select(f => new object?[] { f.Id, f.Label, f.Kind,
                f.Required ? "Yes" : "No", f.Order, f.Active ? "Active" : "Inactive" }).ToList(),
                ["ID", "Field", "Type", "Required", "Display order", "Status"], [], 370);
            grid = table.Grid;
            content.Content = table.View;
        }
    }

    private void EditField(string scope, FieldDefinition? field, Window owner)
    {
        var form = Form(field is null ? "Add custom field" : "Edit custom field", owner: owner);
        var name = Field(form.Body, "Field name", new TextBox { Text = field?.Label ?? "", MaxLength = 100 });
        string[] kinds = ["Text", "Integer", "Decimal", "Percentage", "Picklist", "Dependent Picklist"];
        var kind = Field(form.Body, "Field type", new ComboBox { ItemsSource = kinds.Select(T).ToArray(), IsEnabled = field is null,
            SelectedIndex = field is null ? 0 : Array.IndexOf(kinds, field.Kind) });
        var parents = new List<Choice> { new(null, T("No dependency")) };
        parents.AddRange(Store.Definitions(scope).Where(p => p.IsPicklist && (p.Active || p.Id == field?.Parent))
            .Select(p => new Choice(p.Id, p.Label)));
        var parent = Field(form.Body, "Parent picklist", Choices(parents));
        if (field?.Parent is long parentId) parent.SelectedValue = parentId;
        parent.IsEnabled = field is null && kind.SelectedIndex == 5;
        kind.SelectionChanged += (_, _) => { parent.IsEnabled = kind.SelectedIndex == 5; if (!parent.IsEnabled) parent.SelectedIndex = 0; };
        var order = Field(form.Body, "Display order", new TextBox { Text = (field?.Order ?? 0).ToString(CultureInfo.InvariantCulture) });
        var required = Check(form.Body, "Required", field?.Required ?? false);
        var active = Check(form.Body, "Active", field?.Active ?? true);
        Submit(form, "Save field", () =>
        {
            if (!long.TryParse(NumericInput(order.Text), out long position))
                throw new InvalidOperationException("Enter a whole number for the display order.");
            Store.DefineField(field?.Id, scope, name.Text, kinds[kind.SelectedIndex], ChoiceId(parent),
                required.IsChecked == true, position, active.IsChecked == true);
        }, false);
    }

    private void ManageOptions(FieldDefinition field, Window owner)
    {
        if (!field.IsPicklist) throw new InvalidOperationException("Select a picklist field first.");
        var form = Form("Picklist options", 610, owner);
        var buttons = Actions(form.Body);
        var content = new ContentControl { Margin = new Thickness(0, 10, 0, 0) };
        DataGrid? grid = null;
        form.Body.Children.Add(content);
        var parents = field.Parent is long id ? Store.FieldOptions(id) : [];
        buttons.Children.Add(Button("Add picklist option", () => { EditOption(null); Refresh(); }, true, form.Window));
        buttons.Children.Add(Button("Edit picklist option", () =>
        {
            EditOption(Store.FieldOptions(field.Id).Single(option => option.Id == SelectedId(grid!)));
            Refresh();
        }, owner: form.Window));
        Refresh();
        form.Window.ShowDialog();

        void Refresh()
        {
            var table = Table(Store.FieldOptions(field.Id).Select(option => new object?[] { option.Id,
                option.Label, parents.FirstOrDefault(parent => parent.Id == option.Parent)?.Label, option.Active ? "Active" : "Inactive" })
                .ToList(), ["ID", "Option label", "Parent option", "Status"], [], 330);
            grid = table.Grid;
            content.Content = table.View;
        }

        void EditOption(FieldOption? option)
        {
            var edit = Form(option is null ? "Add picklist option" : "Edit picklist option", owner: form.Window);
            var label = Field(edit.Body, "Option label", new TextBox { Text = option?.Label ?? "", MaxLength = 100 });
            ComboBox? parent = null;
            if (field.Parent is not null)
            {
                parent = Field(edit.Body, "Parent option", Choices(parents.Where(p => p.Active || p.Id == option?.Parent)
                    .Select(p => new Choice(p.Id, p.Label)).ToList()));
                if (option is not null) parent.SelectedValue = option.Parent;
                parent.IsEnabled = option is null;
            }
            var active = Check(edit.Body, "Active", option?.Active ?? true);
            Submit(edit, "Save option", () => Store.DefineOption(option?.Id, field.Id, label.Text,
                parent is null ? null : Chosen(parent), active.IsChecked == true), false);
        }
    }
}
