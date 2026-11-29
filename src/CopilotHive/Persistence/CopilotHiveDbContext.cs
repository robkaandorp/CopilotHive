using System.Globalization;
using System.Text.Json;

using CopilotHive.Goals;
using CopilotHive.Persistence.Entities;
using CopilotHive.Services;
using CopilotHive.Workers;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CopilotHive.Persistence;

/// <summary>
/// Entity Framework Core DbContext for the CopilotHive persistence layer.
/// Provides EF Core persistence for goals, releases, iteration summaries, and pipeline
/// state via <see cref="GoalStore"/> and <see cref="PipelineStore"/>.
/// </summary>
// To add a new migration:
//   dotnet ef migrations add <MigrationName> --project src/CopilotHive --startup-project src/CopilotHive
// Migrations are applied automatically at startup via Database.MigrateAsync().
// The Microsoft.EntityFrameworkCore.Design package is referenced in the test project for tooling.
public sealed class CopilotHiveDbContext : DbContext
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>Goals table.</summary>
    public DbSet<Goal> Goals { get; set; } = null!;

    /// <summary>Releases table.</summary>
    public DbSet<Release> Releases { get; set; } = null!;

    /// <summary>Iteration summaries table.</summary>
    public DbSet<IterationSummaryEntity> IterationSummaries { get; set; } = null!;

    /// <summary>Pipeline state table.</summary>
    public DbSet<PipelineEntity> Pipelines { get; set; } = null!;

    /// <summary>Conversation entries table.</summary>
    public DbSet<ConversationEntryEntity> ConversationEntries { get; set; } = null!;

    /// <summary>Task-to-goal mappings table.</summary>
    public DbSet<TaskMappingEntity> TaskMappings { get; set; } = null!;

    /// <summary>Completion receipts table.</summary>
    public DbSet<CompletionReceiptEntity> CompletionReceipts { get; set; } = null!;

    /// <summary>Worker assignment contexts table.</summary>
    public DbSet<WorkerAssignmentContextEntity> WorkerAssignmentContexts { get; set; } = null!;

    /// <summary>
    /// Activated user accounts. Deliberately does NOT hold pending invitations: those live in
    /// <see cref="UserInvitations"/> because <c>users.github_id</c> is NOT NULL and uniquely indexed.
    /// </summary>
    public DbSet<UserEntity> Users { get; set; } = null!;

    /// <summary>
    /// Pending administrator invitations, keyed by NORMALIZED GitHub username. Never selected by the
    /// legacy OAuth-admission or global-token account selector, and never counted as activated users.
    /// </summary>
    public DbSet<UserInvitationEntity> UserInvitations { get; set; } = null!;

    /// <summary>Issues table.</summary>
    public DbSet<Issue> Issues { get; set; } = null!;

    /// <summary>
    /// Creates a new context instance for dependency injection.
    /// </summary>
    public CopilotHiveDbContext(DbContextOptions<CopilotHiveDbContext> options)
        : base(options)
    {
    }

    /// <inheritdoc />
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

        // EF Core 11 throws by default when MigrateAsync() finds no migrations in the assembly.
        // CopilotHive deliberately has none: the schema is reconciled from the model by
        // DatabaseMigration.EnsureSchemaUpToDate, and the startup MigrateAsync() call exists only
        // to apply future migrations once any are added. Keep the pre-11 no-op behavior for that
        // event so both startup and the migration tests continue to work until migrations exist.
        optionsBuilder.ConfigureWarnings(
            warnings => warnings.Log(RelationalEventId.MigrationsNotFound));
    }

    /// <summary>
    /// Creates an in-memory SQLite context for testing. The caller owns the returned
    /// instance and should dispose it when done: the context owns its in-memory
    /// connection, so disposing the context also disposes (closes) that connection,
    /// which destroys the in-memory database.
    /// </summary>
    internal static CopilotHiveDbContext CreateInMemory()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        var options = new DbContextOptionsBuilder<CopilotHiveDbContext>()
            .UseSqlite(connection, contextOwnsConnection: true)
            .Options;

        var context = new CopilotHiveDbContext(options);
        context.Database.EnsureCreated();
        return context;
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        ConfigureGoal(modelBuilder.Entity<Goal>());
        ConfigureRelease(modelBuilder.Entity<Release>());
        ConfigureIterationSummary(modelBuilder.Entity<IterationSummaryEntity>());
        ConfigurePipeline(modelBuilder.Entity<PipelineEntity>());
        ConfigureConversationEntry(modelBuilder.Entity<ConversationEntryEntity>());
        ConfigureTaskMapping(modelBuilder.Entity<TaskMappingEntity>());
        ConfigureCompletionReceipt(modelBuilder.Entity<CompletionReceiptEntity>());
        ConfigureWorkerAssignmentContext(modelBuilder.Entity<WorkerAssignmentContextEntity>());
        ConfigureUser(modelBuilder.Entity<UserEntity>());
        ConfigureUserInvitation(modelBuilder.Entity<UserInvitationEntity>());
        ConfigureIssue(modelBuilder.Entity<Issue>());
    }

    /// <summary>
    /// Maps <see cref="UserEntity"/> to the <c>users</c> table. Every column that existed before the
    /// multi-user foundation keeps its exact name, type and constraint — in particular
    /// <c>github_id</c> stays <c>NOT NULL</c> and uniquely indexed. The only ADDED column is
    /// <c>enabled</c>, which existing installations gain through
    /// <see cref="DatabaseMigration"/>'s explicit additive backfill (<c>NOT NULL DEFAULT 1</c>), so
    /// every legacy row reads back as an ENABLED Admin.
    /// </summary>
    /// <remarks>
    /// Neither <c>role</c> nor <c>enabled</c> declares a STORE default in the model, on purpose. EF
    /// Core omits a column with a store default from the INSERT whenever its value equals the CLR
    /// default of its type, and lets the store default win: for a <c>bool</c> that means an explicit
    /// <c>false</c> (a DISABLED account) would be silently stored as enabled, and for the role enum an
    /// explicit <see cref="UserRole.Viewer"/> would silently become <see cref="UserRole.Admin"/>. Both
    /// are real, meaningful states here, so both columns are always written explicitly and the
    /// legacy-schema <c>DEFAULT</c>s are handled by the schema migration instead.
    /// </remarks>
    private static void ConfigureUser(EntityTypeBuilder<UserEntity> entity)
    {
        entity.ToTable("users");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.GitHubId).HasColumnName("github_id").IsRequired();
        entity.Property(e => e.Username).HasColumnName("username").IsRequired();
        entity.Property(e => e.DisplayName).HasColumnName("display_name");
        entity.Property(e => e.AvatarUrl).HasColumnName("avatar_url");
        entity.Property(e => e.Email).HasColumnName("email");
        entity.Property(e => e.AccessToken).HasColumnName("access_token").IsRequired();
        entity.Property(e => e.RefreshToken).HasColumnName("refresh_token");
        entity.Property(e => e.TokenExpiresAt).HasColumnName("token_expires_at");

        // The role is written through the SHARED validated conversion: lowercase text on the wire,
        // and an unrecognised persisted value throws instead of becoming a fallback role. The legacy
        // text value 'admin' is byte-identical to this conversion's Admin output.
        entity.Property(e => e.Role)
            .HasColumnName("role")
            .IsRequired()
            .HasConversion(UserRoleConverter);

        // ADDITIVE column. DatabaseMigration adds it to an existing users table as
        // "NOT NULL DEFAULT 1", so every pre-existing row upgrades to an ENABLED account.
        entity.Property(e => e.Enabled)
            .HasColumnName("enabled")
            .IsRequired()
            .ValueGeneratedNever();

        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.LastLoginAt).HasColumnName("last_login_at");

        entity.HasIndex(e => e.GitHubId).IsUnique();
    }

    /// <summary>
    /// Maps <see cref="UserInvitationEntity"/> to its own <c>user_invitations</c> table. The
    /// normalized username carries a UNIQUE index, so duplicate invitations are rejected by the
    /// DATABASE rather than by a read-then-insert race. There is deliberately NO foreign key to
    /// <c>users</c>: an invitation records the activated account id as an additive reference, and it
    /// must survive independently of the account row (nothing cascades).
    /// </summary>
    private static void ConfigureUserInvitation(EntityTypeBuilder<UserInvitationEntity> entity)
    {
        entity.ToTable("user_invitations");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.NormalizedUsername).HasColumnName("normalized_username").IsRequired();
        entity.Property(e => e.Role)
            .HasColumnName("role")
            .IsRequired()
            .HasConversion(UserRoleConverter);
        entity.Property(e => e.Enabled).HasColumnName("enabled").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.RevokedAt).HasColumnName("revoked_at");
        entity.Property(e => e.ActivatedUserId).HasColumnName("activated_user_id");
        entity.Property(e => e.ActivatedAt).HasColumnName("activated_at");

        entity.HasIndex(e => e.NormalizedUsername)
            .HasDatabaseName("idx_user_invitations_normalized_username")
            .IsUnique();
    }

    private static void ConfigureIssue(EntityTypeBuilder<Issue> entity)
    {
        entity.ToTable("issues");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.Type).HasColumnName("type").IsRequired().HasConversion(LowercaseEnumConverter<IssueType>());
        entity.Property(e => e.Title).HasColumnName("title").IsRequired();
        entity.Property(e => e.Description).HasColumnName("description").IsRequired();
        entity.Property(e => e.Severity).HasColumnName("severity").IsRequired().HasConversion(LowercaseEnumConverter<IssueSeverity>()).HasDefaultValue(IssueSeverity.Low);
        entity.Property(e => e.Status).HasColumnName("status").IsRequired().HasConversion(LowercaseEnumConverter<IssueStatus>()).HasDefaultValue(IssueStatus.Open);
        entity.Property(e => e.RepositoryNames).HasColumnName("repository_names").HasJsonConversion<List<string>>();
        entity.Property(e => e.SourceGoalId).HasColumnName("source_goal_id");
        entity.Property(e => e.SourceRole).HasColumnName("source_role");
        entity.Property(e => e.SourceIteration).HasColumnName("source_iteration");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired().HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.ResolvedAt).HasColumnName("resolved_at").HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.LinkedGoalId).HasColumnName("linked_goal_id");

        entity.HasIndex(e => e.Status).HasDatabaseName("idx_issues_status");
        entity.HasIndex(e => e.SourceGoalId).HasDatabaseName("idx_issues_source_goal");
        entity.HasIndex(e => e.CreatedAt).HasDatabaseName("idx_issues_created_at").IsDescending();
    }

    private static void ConfigureTaskMapping(EntityTypeBuilder<TaskMappingEntity> entity)
    {
        entity.ToTable("task_mappings");

        entity.HasKey(e => e.TaskId);
        entity.Property(e => e.TaskId).HasColumnName("task_id");
        entity.Property(e => e.GoalId).HasColumnName("goal_id").IsRequired();
    }

    private static void ConfigureCompletionReceipt(EntityTypeBuilder<CompletionReceiptEntity> entity)
    {
        entity.ToTable("completion_receipts");

        entity.HasKey(e => e.TaskId);
        entity.Property(e => e.TaskId).HasColumnName("task_id");
        entity.Property(e => e.GoalId).HasColumnName("goal_id").IsRequired();
        entity.Property(e => e.PayloadJson).HasColumnName("payload_json").IsRequired();
        entity.Property(e => e.FirstStoredAtUtc).HasColumnName("first_stored_at_utc").IsRequired().HasConversion(DateTimeToIsoConverter);
    }

    /// <summary>
    /// Maps <see cref="WorkerAssignmentContextEntity"/> to the <c>worker_assignment_contexts</c> table:
    /// the durable, INSERT-ONCE typed-column record of the server's intended binding for one dispatched
    /// task.
    /// <para>
    /// The role and phase use the SHARED lowercase enum converter and the timestamp uses the SHARED UTC
    /// <c>"O"</c>-format converter — no new convention is invented. There is deliberately NO foreign key
    /// and NO cascade relationship to <c>pipelines</c> or <c>task_mappings</c>: deleting a transient
    /// pipeline or routing row must not erase the recorded assignment context.
    /// </para>
    /// </summary>
    private static void ConfigureWorkerAssignmentContext(EntityTypeBuilder<WorkerAssignmentContextEntity> entity)
    {
        entity.ToTable("worker_assignment_contexts");

        entity.HasKey(e => e.TaskId);
        entity.Property(e => e.TaskId).HasColumnName("task_id");
        entity.Property(e => e.GoalId).HasColumnName("goal_id").IsRequired();
        entity.Property(e => e.WorkerId).HasColumnName("worker_id").IsRequired();
        entity.Property(e => e.Role).HasColumnName("role").IsRequired().HasConversion(LowercaseEnumConverter<WorkerRole>());
        entity.Property(e => e.Phase).HasColumnName("phase").IsRequired().HasConversion(LowercaseEnumConverter<GoalPhase>());
        entity.Property(e => e.Model).HasColumnName("model").IsRequired();
        entity.Property(e => e.Iteration).HasColumnName("iteration").IsRequired();
        entity.Property(e => e.Occurrence).HasColumnName("occurrence").IsRequired();
        entity.Property(e => e.Attempt).HasColumnName("attempt").IsRequired();
        entity.Property(e => e.FirstAssignedAtUtc).HasColumnName("first_assigned_at_utc").IsRequired().HasConversion(DateTimeToIsoConverter);
    }

    private static void ConfigureGoal(EntityTypeBuilder<Goal> entity)
    {
        entity.ToTable("goals");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.Description).HasColumnName("description").IsRequired();
        entity.Property(e => e.Status).HasColumnName("status").IsRequired().HasConversion(LowercaseEnumConverter<GoalStatus>());
        entity.Property(e => e.Priority).HasColumnName("priority").IsRequired().HasConversion(LowercaseEnumConverter<GoalPriority>());
        entity.Property(e => e.Scope).HasColumnName("scope").IsRequired().HasConversion(LowercaseEnumConverter<GoalScope>());
        entity.Property(e => e.ReviewStatus).HasColumnName("review_status").IsRequired().HasConversion(LowercaseEnumConverter<ReviewStatus>()).HasDefaultValue(ReviewStatus.None);
        entity.Property(e => e.RepositoryNames).HasColumnName("repositories").HasJsonConversion<List<string>>();
        entity.Property(e => e.TargetRepositoryNames).HasColumnName("target_repositories");
        entity.Property(e => e.Metadata).HasColumnName("metadata").HasJsonConversion<Dictionary<string, string>>();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired().HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.StartedAt).HasColumnName("started_at").HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.CompletedAt).HasColumnName("completed_at").HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.Iterations).HasColumnName("iterations");
        entity.Property(e => e.FailureReason).HasColumnName("failure_reason");
        entity.Property(e => e.Notes).HasColumnName("notes").HasJsonConversion<List<string>>();
        entity.Property(e => e.PhaseDurations).HasColumnName("phase_durations").HasJsonConversion<Dictionary<string, double>?>();
        entity.Property(e => e.TotalDurationSeconds).HasColumnName("total_duration_seconds");
        entity.Property(e => e.DependsOn).HasColumnName("depends_on").HasJsonConversion<List<string>>();
        entity.Property(e => e.Documents).HasColumnName("documents").HasJsonConversion<List<string>>();
        entity.Property(e => e.BranchCleanedUp).HasColumnName("branch_cleaned_up").IsRequired();
        entity.Property(e => e.MergeCommitHash).HasColumnName("merge_commit_hash");
        entity.Property(e => e.ReleaseId).HasColumnName("release_id");

        // Nullable by design: SQL NULL is the "nothing recorded" marker (a legacy row, or no call of
        // that kind yet) and must stay distinct from a stored summary with zero entries. Both kinds
        // accumulate independently, so they get one column each. No default value is configured, so
        // ordinary newly-inserted rows leave both columns SQL NULL, and an existing database gains
        // them through DatabaseMigration.EnsureSchemaUpToDate → ReconcileColumns (nullable, so
        // ALTER TABLE ADD COLUMN works without a migration).
        entity.Property(e => e.BrainUsage).HasColumnName("brain_usage").HasJsonConversion<SharpCoder.UsageSummary?>();
        entity.Property(e => e.ReviewUsage).HasColumnName("review_usage").HasJsonConversion<SharpCoder.UsageSummary?>();

        // Derived collection loaded separately by GoalStore.
        entity.Ignore(e => e.IterationSummaries);

        // Shadow properties for columns the domain model doesn't expose.
        entity.Property<string?>("Title").HasColumnName("title");
        entity.Property<string?>("SourceConversationId").HasColumnName("source_conversation_id");
    }

    private static void ConfigureRelease(EntityTypeBuilder<Release> entity)
    {
        entity.ToTable("releases");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.Property(e => e.Tag).HasColumnName("tag").IsRequired();
        entity.Property(e => e.Status).HasColumnName("status").IsRequired().HasConversion(LowercaseEnumConverter<ReleaseStatus>());
        entity.Property(e => e.ExecutionState).HasColumnName("execution_state").IsRequired().HasConversion(LowercaseEnumConverter<ReleaseExecutionState>()).HasDefaultValue(ReleaseExecutionState.None);
        entity.Property(e => e.Notes).HasColumnName("notes");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired().HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.ReleasedAt).HasColumnName("released_at").HasConversion(DateTimeToIsoConverter);
        entity.Property(e => e.RepositoryNames).HasColumnName("repositories").HasJsonConversion<List<string>>();
    }

    private static void ConfigureIterationSummary(EntityTypeBuilder<IterationSummaryEntity> entity)
    {
        entity.ToTable("goal_iterations");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.GoalId).HasColumnName("goal_id").IsRequired();
        entity.Property(e => e.Iteration).HasColumnName("iteration").IsRequired();
        entity.Property(e => e.PhasesJson).HasColumnName("phases_json");
        entity.Property(e => e.TestTotal).HasColumnName("test_total");
        entity.Property(e => e.TestPassed).HasColumnName("test_passed");
        entity.Property(e => e.TestFailed).HasColumnName("test_failed");
        entity.Property(e => e.ReviewVerdict).HasColumnName("review_verdict");
        entity.Property(e => e.NotesJson).HasColumnName("notes_json");
        entity.Property(e => e.PhaseOutputsJson).HasColumnName("phase_outputs_json");
        entity.Property(e => e.ClarificationsJson).HasColumnName("clarifications_json");
        entity.Property(e => e.BuildSuccess).HasColumnName("build_success").IsRequired();
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();

        entity.HasOne<Goal>()
            .WithMany()
            .HasForeignKey(e => e.GoalId)
            .HasPrincipalKey(g => g.Id)
            .OnDelete(DeleteBehavior.Cascade)
            .HasConstraintName("FK_goal_iterations_goals_GoalId");

        entity.HasIndex(e => e.GoalId).HasDatabaseName("idx_goal_iterations_goal");
        entity.HasIndex(e => new { e.GoalId, e.Iteration })
            .HasDatabaseName("idx_goal_iterations_goal_iteration")
            .IsUnique();
    }

    private static void ConfigurePipeline(EntityTypeBuilder<PipelineEntity> entity)
    {
        entity.ToTable("pipelines");

        entity.HasKey(e => e.GoalId);
        entity.Property(e => e.GoalId).HasColumnName("goal_id");
        entity.Property(e => e.Description).HasColumnName("description").IsRequired();
        entity.Property(e => e.GoalJson).HasColumnName("goal_json").IsRequired();
        entity.Property(e => e.Phase).HasColumnName("phase").IsRequired().HasDefaultValue("Planning");
        entity.Property(e => e.Iteration).HasColumnName("iteration").IsRequired().HasDefaultValue(1);
        entity.Property(e => e.ReviewRetries).HasColumnName("review_retries").IsRequired().HasDefaultValue(0);
        entity.Property(e => e.TestRetries).HasColumnName("test_retries").IsRequired().HasDefaultValue(0);
        entity.Property(e => e.ImproverRetries).HasColumnName("improver_retries").IsRequired().HasDefaultValue(0);
        entity.Property(e => e.MaxRetries).HasColumnName("max_retries").IsRequired().HasDefaultValue(3);
        entity.Property(e => e.MaxIterations).HasColumnName("max_iterations").IsRequired().HasDefaultValue(10);
        entity.Property(e => e.ActiveTaskId).HasColumnName("active_task_id");
        entity.Property(e => e.CoderBranch).HasColumnName("coder_branch");
        entity.Property(e => e.PlanJson).HasColumnName("plan_json");
        entity.Property(e => e.PhaseOutputs).HasColumnName("phase_outputs").IsRequired().HasDefaultValue("{}");
        entity.Property(e => e.MetricsJson).HasColumnName("metrics_json").IsRequired().HasDefaultValue("{}");
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.CompletedAt).HasColumnName("completed_at");
        entity.Property(e => e.GoalStartedAt).HasColumnName("goal_started_at");
        entity.Property(e => e.MergeCommitHash).HasColumnName("merge_commit_hash");
        entity.Property(e => e.RoleSessionsJson).HasColumnName("role_sessions_json").IsRequired().HasDefaultValue("{}");
        entity.Property(e => e.IterationStartSha).HasColumnName("iteration_start_sha");
        entity.Property(e => e.PhaseOccurrence).HasColumnName("phase_occurrence").IsRequired().HasDefaultValue(1);
        entity.Property(e => e.MachinePhase).HasColumnName("machine_phase");
        entity.Property(e => e.PhaseLogJson).HasColumnName("phase_log_json");

        // Nullable by design: SQL NULL is the legacy-absence marker and must stay distinct from a
        // stored version-1 payload with empty collections. No default value is configured, so
        // ordinary newly-inserted rows leave the column SQL NULL.
        entity.Property(e => e.WorkSlotRegistryJson).HasColumnName("work_slot_registry_json");
    }

    private static void ConfigureConversationEntry(EntityTypeBuilder<ConversationEntryEntity> entity)
    {
        entity.ToTable("conversation_entries");

        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id").ValueGeneratedOnAdd();
        entity.Property(e => e.GoalId).HasColumnName("goal_id").IsRequired();
        entity.Property(e => e.Seq).HasColumnName("seq").IsRequired();
        entity.Property(e => e.Role).HasColumnName("role").IsRequired();
        entity.Property(e => e.Content).HasColumnName("content").IsRequired();
        entity.Property(e => e.Iteration).HasColumnName("iteration");
        entity.Property(e => e.Purpose).HasColumnName("purpose");

        entity.HasOne<PipelineEntity>()
            .WithMany()
            .HasForeignKey(e => e.GoalId)
            .HasPrincipalKey(p => p.GoalId);

        entity.HasIndex(e => new { e.GoalId, e.Seq }).HasDatabaseName("idx_conversation_goal");
    }

    internal static ValueConverter<T, string?> JsonConverter<T>()
    {
        return new ValueConverter<T, string?>(
            v => ReferenceEquals(v, null) ? null : JsonSerializer.Serialize(v, JsonOptions),
            s => string.IsNullOrEmpty(s) ? default! : JsonSerializer.Deserialize<T>(s, JsonOptions)!);
    }

    internal static ValueComparer<T> JsonComparer<T>()
    {
        return new ValueComparer<T>(
            (a, b) => JsonSerializer.Serialize(a, JsonOptions) == JsonSerializer.Serialize(b, JsonOptions),
            v => JsonSerializer.Serialize(v, JsonOptions).GetHashCode(),
            v => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(v, JsonOptions), JsonOptions)!);
    }

    private static ValueConverter LowercaseEnumConverter<TEnum>()
        where TEnum : struct, Enum
    {
        return new ValueConverter<TEnum, string>(
            e => e.ToString().ToLowerInvariant(),
            s => Enum.Parse<TEnum>(s, true));
    }

    /// <summary>
    /// The SHARED validated persistence conversion for <see cref="UserRole"/>: lowercase role text in
    /// both directions, through <see cref="UserRoleText"/>. Unlike the generic
    /// <see cref="LowercaseEnumConverter{TEnum}"/> it is TOTAL on both sides — an undefined enum value
    /// cannot be written, and an unrecognised persisted value throws instead of silently becoming a
    /// role (the generic converter would happily parse <c>"2"</c> into <c>(TEnum)2</c>).
    /// </summary>
    private static readonly ValueConverter<UserRole, string> UserRoleConverter =
        new ValueConverter<UserRole, string>(
            role => UserRoleText.Format(role),
            text => UserRoleText.Parse(text));

    /// <summary>
    /// Normalizes a <see cref="DateTime"/> to UTC regardless of the machine's local timezone,
    /// so persisted timestamps are always canonical (no timezone-dependent drift on round-trip).
    /// </summary>
    private static DateTime NormalizeToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    // Uses DateTimeStyles.RoundtripKind so a "Z"-suffixed value parses back with
    // DateTimeKind.Utc instead of being silently converted to the local timezone
    // offset (the default DateTime.ParseExact behavior without RoundtripKind).
    private static readonly ValueConverter DateTimeToIsoConverter = new ValueConverter<DateTime, string>(
        d => NormalizeToUtc(d).ToString("O", CultureInfo.InvariantCulture),
        s => NormalizeToUtc(DateTime.ParseExact(s, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
}

/// <summary>
/// Extension helpers for applying JSON value converters in EF Core model configuration.
/// </summary>
file static class ConversionExtensions
{
    public static PropertyBuilder<TProperty> HasJsonConversion<TProperty>(this PropertyBuilder<TProperty> propertyBuilder)
    {
        var converter = CopilotHiveDbContext.JsonConverter<TProperty>();
        var comparer = CopilotHiveDbContext.JsonComparer<TProperty>();
        return propertyBuilder.HasConversion(converter, comparer);
    }
}
