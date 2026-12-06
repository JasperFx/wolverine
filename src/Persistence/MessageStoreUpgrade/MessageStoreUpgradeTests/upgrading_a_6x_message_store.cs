namespace MessageStoreUpgrade;

// GH-6209. The 6.x -> 7.0 upgrade, store by store

public class upgrading_a_6x_postgresql_message_store() : MessageStoreUpgradeCompliance(new PostgresqlUpgradeStore());

public class upgrading_a_6x_marten_message_store() : MessageStoreUpgradeCompliance(new MartenUpgradeStore());

public class upgrading_a_6x_sqlserver_message_store() : MessageStoreUpgradeCompliance(new SqlServerUpgradeStore());

public class upgrading_a_6x_mysql_message_store() : MessageStoreUpgradeCompliance(new MySqlUpgradeStore());

public class upgrading_a_6x_oracle_message_store() : MessageStoreUpgradeCompliance(new OracleUpgradeStore());

public class upgrading_a_6x_sqlite_message_store() : MessageStoreUpgradeCompliance(new SqliteUpgradeStore());
