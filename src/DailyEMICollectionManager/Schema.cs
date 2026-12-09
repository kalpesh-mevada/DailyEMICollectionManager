namespace DailyEMICollectionManager;

internal static class Schema
{
    public const int ApplicationId = 1145392457;
    public static int Version => Migrations.Length;

    public static readonly string[] Migrations =
    [
        """
        CREATE TABLE users(id INTEGER PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE,
            salt TEXT NOT NULL, hash TEXT NOT NULL, iterations INTEGER NOT NULL,
            role TEXT NOT NULL CHECK(role IN ('Administrator','Collector')));
        CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT NOT NULL, phone TEXT NOT NULL);
        CREATE TABLE accounts(id INTEGER PRIMARY KEY, reference TEXT NOT NULL UNIQUE COLLATE NOCASE,
            customer_id INTEGER NOT NULL REFERENCES customers, total INTEGER NOT NULL CHECK(total > 0),
            first_due TEXT NOT NULL, installment_count INTEGER NOT NULL CHECK(installment_count > 0));
        CREATE TABLE installments(id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts,
            due_date TEXT NOT NULL, amount INTEGER NOT NULL CHECK(amount > 0), UNIQUE(account_id,due_date));
        CREATE TABLE payments(id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL REFERENCES accounts,
            paid_on TEXT NOT NULL, amount INTEGER NOT NULL CHECK(amount > 0), method TEXT NOT NULL,
            user_id INTEGER NOT NULL REFERENCES users);
        CREATE TABLE allocations(payment_id INTEGER NOT NULL REFERENCES payments,
            installment_id INTEGER NOT NULL REFERENCES installments, amount INTEGER NOT NULL CHECK(amount > 0),
            PRIMARY KEY(payment_id,installment_id));
        CREATE TABLE reversals(payment_id INTEGER PRIMARY KEY REFERENCES payments, reason TEXT NOT NULL,
            reversed_on TEXT NOT NULL, user_id INTEGER NOT NULL REFERENCES users);
        CREATE TABLE receipts(payment_id INTEGER PRIMARY KEY REFERENCES payments, content TEXT NOT NULL);
        CREATE TABLE audit(id INTEGER PRIMARY KEY, occurred_at TEXT NOT NULL, actor TEXT NOT NULL,
            action TEXT NOT NULL, detail TEXT NOT NULL);
        CREATE TABLE custom_fields(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE,
            kind TEXT NOT NULL CHECK(kind IN ('Text','Picklist')), parent_id INTEGER REFERENCES custom_fields);
        CREATE TABLE picklist_options(id INTEGER PRIMARY KEY, field_id INTEGER NOT NULL REFERENCES custom_fields,
            label TEXT NOT NULL COLLATE NOCASE, parent_option_id INTEGER REFERENCES picklist_options);
        CREATE UNIQUE INDEX unique_picklist_option ON picklist_options(field_id,label,ifnull(parent_option_id,0));
        CREATE TABLE customer_values(customer_id INTEGER NOT NULL REFERENCES customers,
            field_id INTEGER NOT NULL REFERENCES custom_fields, value TEXT, option_id INTEGER REFERENCES picklist_options,
            CHECK((value IS NULL) != (option_id IS NULL)), PRIMARY KEY(customer_id,field_id));
        CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        INSERT INTO settings VALUES('Business name','Daily EMI Collection Manager');
        """,
        """
        CREATE INDEX accounts_customer ON accounts(customer_id);
        CREATE INDEX installments_due ON installments(due_date);
        CREATE INDEX payments_account ON payments(account_id);
        CREATE INDEX allocations_installment ON allocations(installment_id);
        """,
        """
        ALTER TABLE customers ADD COLUMN address TEXT NOT NULL DEFAULT '';
        ALTER TABLE customers ADD COLUMN notes TEXT NOT NULL DEFAULT '';
        ALTER TABLE accounts ADD COLUMN disbursed_on TEXT;
        ALTER TABLE accounts ADD COLUMN daily_emi INTEGER;
        ALTER TABLE payments ADD COLUMN payment_reference TEXT NOT NULL DEFAULT '';
        ALTER TABLE payments ADD COLUMN submission_id TEXT;
        ALTER TABLE users ADD COLUMN active INTEGER NOT NULL DEFAULT 1;
        CREATE UNIQUE INDEX payment_submission ON payments(submission_id);
        CREATE INDEX payments_date ON payments(paid_on);
        CREATE TABLE field_definitions(
            id INTEGER PRIMARY KEY, scope TEXT NOT NULL CHECK(scope IN ('Customer','Finance account')),
            label TEXT NOT NULL COLLATE NOCASE,
            kind TEXT NOT NULL CHECK(kind IN ('Text','Integer','Decimal','Percentage','Picklist','Dependent Picklist')),
            parent_id INTEGER REFERENCES field_definitions, required INTEGER NOT NULL DEFAULT 0,
            display_order INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 1,
            UNIQUE(scope,label));
        CREATE TABLE field_options(
            id INTEGER PRIMARY KEY, field_id INTEGER NOT NULL REFERENCES field_definitions,
            label TEXT NOT NULL COLLATE NOCASE, parent_option_id INTEGER REFERENCES field_options,
            active INTEGER NOT NULL DEFAULT 1);
        CREATE UNIQUE INDEX field_option_label ON field_options(field_id,label,ifnull(parent_option_id,0));
        CREATE TABLE field_values(
            field_id INTEGER NOT NULL REFERENCES field_definitions,
            customer_id INTEGER REFERENCES customers, account_id INTEGER REFERENCES accounts,
            value TEXT, option_id INTEGER REFERENCES field_options,
            CHECK((customer_id IS NULL) != (account_id IS NULL)),
            CHECK((value IS NULL) != (option_id IS NULL)),
            UNIQUE(field_id,customer_id), UNIQUE(field_id,account_id));
        INSERT INTO field_definitions(id,scope,label,kind,parent_id)
            SELECT id,'Customer',name,CASE WHEN parent_id IS NULL THEN kind ELSE 'Dependent Picklist' END,parent_id
            FROM custom_fields;
        INSERT INTO field_options(id,field_id,label,parent_option_id)
            SELECT id,field_id,label,parent_option_id FROM picklist_options;
        INSERT INTO field_values(field_id,customer_id,value,option_id)
            SELECT field_id,customer_id,value,option_id FROM customer_values;
        """,
        """
        ALTER TABLE receipts ADD COLUMN currency_code TEXT NOT NULL DEFAULT 'INR';
        """,
        """
        ALTER TABLE accounts ADD COLUMN daily_emi_effective TEXT;
        CREATE TABLE field_definitions_v5(
            id INTEGER PRIMARY KEY, scope TEXT NOT NULL CHECK(scope IN
                ('Customer','Finance account','Daily Collection','Overdue','Payment history',
                 'All Customer Report','Administration','Profile Settings')),
            label TEXT NOT NULL COLLATE NOCASE,
            kind TEXT NOT NULL CHECK(kind IN ('Text','Integer','Decimal','Percentage','Picklist','Dependent Picklist')),
            parent_id INTEGER REFERENCES field_definitions_v5, required INTEGER NOT NULL DEFAULT 0,
            display_order INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 1, UNIQUE(scope,label));
        CREATE TABLE field_options_v5(
            id INTEGER PRIMARY KEY, field_id INTEGER NOT NULL REFERENCES field_definitions_v5,
            label TEXT NOT NULL COLLATE NOCASE, parent_option_id INTEGER REFERENCES field_options_v5,
            active INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE field_values_v5(
            field_id INTEGER NOT NULL REFERENCES field_definitions_v5, customer_id INTEGER REFERENCES customers,
            account_id INTEGER REFERENCES accounts, value TEXT, option_id INTEGER REFERENCES field_options_v5,
            CHECK((customer_id IS NULL) != (account_id IS NULL)),
            CHECK((value IS NULL) != (option_id IS NULL)),
            UNIQUE(field_id,customer_id), UNIQUE(field_id,account_id));
        INSERT INTO field_definitions_v5 SELECT * FROM field_definitions;
        INSERT INTO field_options_v5 SELECT * FROM field_options;
        INSERT INTO field_values_v5 SELECT * FROM field_values;
        DROP TABLE field_values;
        DROP TABLE field_options;
        DROP TABLE field_definitions;
        ALTER TABLE field_definitions_v5 RENAME TO field_definitions;
        ALTER TABLE field_options_v5 RENAME TO field_options;
        ALTER TABLE field_values_v5 RENAME TO field_values;
        CREATE UNIQUE INDEX field_option_label ON field_options(field_id,label,ifnull(parent_option_id,0));
        CREATE TABLE module_field_values(
            field_id INTEGER NOT NULL REFERENCES field_definitions, record_key TEXT NOT NULL,
            value TEXT, option_id INTEGER REFERENCES field_options,
            CHECK((value IS NULL) != (option_id IS NULL)), PRIMARY KEY(field_id,record_key));
        """,
        """
        CREATE TABLE field_definitions_v6(
            id INTEGER PRIMARY KEY, scope TEXT NOT NULL CHECK(scope IN
                ('Customer','Finance account','Daily Collection','Overdue','Payment history',
                 'All Customer Report','Administration','Profile Settings','Backup & Restore')),
            label TEXT NOT NULL COLLATE NOCASE,
            kind TEXT NOT NULL CHECK(kind IN ('Text','Integer','Decimal','Percentage','Picklist','Dependent Picklist')),
            parent_id INTEGER REFERENCES field_definitions_v6, required INTEGER NOT NULL DEFAULT 0,
            display_order INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 1, UNIQUE(scope,label));
        CREATE TABLE field_options_v6(
            id INTEGER PRIMARY KEY, field_id INTEGER NOT NULL REFERENCES field_definitions_v6,
            label TEXT NOT NULL COLLATE NOCASE, parent_option_id INTEGER REFERENCES field_options_v6,
            active INTEGER NOT NULL DEFAULT 1);
        CREATE TABLE field_values_v6(
            field_id INTEGER NOT NULL REFERENCES field_definitions_v6, customer_id INTEGER REFERENCES customers,
            account_id INTEGER REFERENCES accounts, value TEXT, option_id INTEGER REFERENCES field_options_v6,
            CHECK((customer_id IS NULL) != (account_id IS NULL)), CHECK((value IS NULL) != (option_id IS NULL)),
            UNIQUE(field_id,customer_id), UNIQUE(field_id,account_id));
        CREATE TABLE module_field_values_v6(
            field_id INTEGER NOT NULL REFERENCES field_definitions_v6, record_key TEXT NOT NULL,
            value TEXT, option_id INTEGER REFERENCES field_options_v6,
            CHECK((value IS NULL) != (option_id IS NULL)), PRIMARY KEY(field_id,record_key));
        INSERT INTO field_definitions_v6 SELECT * FROM field_definitions;
        INSERT INTO field_options_v6 SELECT * FROM field_options;
        INSERT INTO field_values_v6 SELECT * FROM field_values;
        INSERT INTO module_field_values_v6 SELECT * FROM module_field_values;
        DROP TABLE module_field_values;
        DROP TABLE field_values;
        DROP TABLE field_options;
        DROP TABLE field_definitions;
        ALTER TABLE field_definitions_v6 RENAME TO field_definitions;
        ALTER TABLE field_options_v6 RENAME TO field_options;
        ALTER TABLE field_values_v6 RENAME TO field_values;
        ALTER TABLE module_field_values_v6 RENAME TO module_field_values;
        CREATE UNIQUE INDEX field_option_label ON field_options(field_id,label,ifnull(parent_option_id,0));
        """,
        """
        ALTER TABLE accounts ADD COLUMN frequency TEXT NOT NULL DEFAULT 'Daily' CHECK(frequency IN ('Daily','Monthly'));
        """
    ];
}
