using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Models;
using DeCloud.Orchestrator.Services;
using DeCloud.Orchestrator.Services.CloudInit;

namespace Orchestrator.Services.Tenant;

/// <summary>
/// PostgreSQL on the common base of our templates, so with the helper program and the login that
/// every VM has. Its role layer is small enough to live here instead of in DeCloud.Builds.
/// </summary>
public sealed partial class TenantVmTemplateSeeder
{
    /// <summary>Goes up with every change below. VMs that exist aren't touched.</summary>
    private const int PostgreSqlTemplateRevision = 2;

    private const string PostgreSqlRole = """
        packages:
          - postgresql
          - postgresql-contrib

        write_files:
          - path: /opt/decloud/postgresql.sh
            permissions: '0700'
            content: |
              #!/bin/bash
              set -e
              main=$(echo /etc/postgresql/*/main)
              cat >"$main/conf.d/decloud.conf" <<'EOF'
              listen_addresses = '*'
              shared_buffers = 256MB
              effective_cache_size = 1GB
              random_page_cost = 1.1
              effective_io_concurrency = 200
              EOF
              printf 'host all all 0.0.0.0/0 scram-sha-256\nhost all all ::/0 scram-sha-256\n' >>"$main/pg_hba.conf"
              systemctl restart postgresql
              cd /
              runuser -u postgres -- createdb decloud
              PASSWORD='__ADMIN_PASSWORD__'
              if [ -n "$PASSWORD" ]; then
                echo "ALTER USER postgres PASSWORD '$PASSWORD';" | runuser -u postgres -- psql -q
              fi

          - path: /etc/motd
            permissions: '0644'
            content: |
              PostgreSQL database - DeCloud
                Database: decloud, user: postgres, password: the password of this VM
                On this VM:  runuser -u postgres -- psql decloud
                Logs:        journalctl -u postgresql -f

        runcmd:
          - bash /opt/decloud/postgresql.sh
        """;

    private async Task<VmTemplate> BuildPostgreSqlTemplateAsync(CancellationToken ct) => new()
    {
        Slug = "postgresql",
        Name = "PostgreSQL Database",
        Version = "1.1.0",
        Revision = PostgreSqlTemplateRevision,
        Category = "databases",
        Description = "PostgreSQL 15 database server. Connect your other VMs to it privately, or open it to the internet.",
        LongDescription = """
            ## What you get
            - PostgreSQL 15 with a database named `decloud`
            - The user `postgres`, with the password of the VM
            - A private connection from another of your VMs gets its own user and password by itself

            ## Connect another VM (recommended)
            Open the page of the VM that needs the database, choose **Connect to another VM**, and pick this one.
            Your programs there find the address, user and password in `/etc/decloud/connections.env`.

            ## Connect from outside
            If the port is open to the internet, **Ports & direct access** on this VM's page shows its address and port:
            ```bash
            psql "host=<address> port=<port> user=postgres dbname=decloud sslmode=require"
            ```

            There are no automatic backups inside the VM. Make your own with `pg_dump`.
            """,
        AuthorId = "platform",
        AuthorName = "DeCloud",
        SourceUrl = "https://www.postgresql.org/",
        License = "PostgreSQL",
        Tags = ["database", "postgresql", "sql", "postgres"],

        MinimumSpec = new VmSpec
        {
            VirtualCpuCores = 2,
            MemoryBytes = 2L * 1024 * 1024 * 1024,
            DiskBytes = 20L * 1024 * 1024 * 1024,
            ImageId = "debian-12", // has PostgreSQL 15
        },
        RecommendedSpec = new VmSpec
        {
            VirtualCpuCores = 4,
            MemoryBytes = 8L * 1024 * 1024 * 1024,
            DiskBytes = 50L * 1024 * 1024 * 1024,
            ImageId = "debian-12",
        },

        CloudInitTemplate = TemplateComposer.Compose(
            await _httpClient.GetStringAsync(BaseTenantUrl, ct), PostgreSqlRole,
            baseName: "base-tenant.yaml", roleName: "postgresql"),
        Variables = BaseTenantVariables.Build(),
        DefaultUsername = "root",
        UseGeneratedPassword = true,

        ExposedPorts =
        [
            new TemplatePort
            {
                Port = 5432,
                Protocol = "tcp",
                Description = "PostgreSQL Database",
                IsPublic = true,
                ReadinessCheck = new ServiceCheck
                {
                    Strategy = CheckStrategy.ExecCommand,
                    ExecCommand = "pg_isready -U postgres",
                    TimeoutSeconds = 300,
                },
                // What one connected VM stores, the others can use too: all act as line_users.
                LineLogin = new LineLogin
                {
                    Create = """
                        cd / && runuser -u postgres -- psql -q -v ON_ERROR_STOP=1 -d decloud <<'SQL'
                        \getenv user LINE_USER
                        \getenv password LINE_PASSWORD
                        SELECT 'CREATE ROLE line_users' WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'line_users') \gexec
                        SELECT format('CREATE ROLE %I IN ROLE line_users', :'user') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'user') \gexec
                        ALTER ROLE :"user" LOGIN PASSWORD :'password';
                        ALTER ROLE :"user" SET role = 'line_users';
                        GRANT ALL ON DATABASE decloud TO line_users;
                        GRANT ALL ON SCHEMA public TO line_users;
                        SQL

                        """,
                    Remove = """
                        cd / && runuser -u postgres -- psql -q -v ON_ERROR_STOP=1 -d decloud <<'SQL'
                        \getenv user LINE_USER
                        SELECT format('ALTER ROLE %I NOLOGIN', :'user') WHERE EXISTS (SELECT FROM pg_roles WHERE rolname = :'user') \gexec
                        SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE usename = :'user';
                        SQL

                        """,
                    Values = new Dictionary<string, string> { ["DATABASE"] = "decloud" },
                },
            },
        ],

        EstimatedCostPerHour = 0.05m,
        Status = TemplateStatus.Published,
        Visibility = TemplateVisibility.Public,
        IsFeatured = true,
        IsVerified = true,
        PricingModel = TemplatePricingModel.Free,
        RatingDistribution = new int[5],
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };
}
