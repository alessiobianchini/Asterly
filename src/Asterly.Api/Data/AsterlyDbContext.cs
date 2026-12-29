using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Asterly.Api.Data;

/// <summary>
/// EF Core SQLite database context for Asterly runtime configuration, chat history, and HITL approvals.
/// </summary>
public class AsterlyDbContext(DbContextOptions<AsterlyDbContext> options) : DbContext(options)
{
    public DbSet<LlmEndpoint> LlmEndpoints => Set<LlmEndpoint>();
    public DbSet<BotDefinition> Bots => Set<BotDefinition>();
    public DbSet<ChatRoom> ChatRooms => Set<ChatRoom>();
    public DbSet<RoomBot> RoomBots => Set<RoomBot>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<PendingApproval> PendingApprovals => Set<PendingApproval>();
    public DbSet<PluginRegistryEntry> PluginRegistryEntries => Set<PluginRegistryEntry>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<RoomMemoryChunk> RoomMemoryChunks => Set<RoomMemoryChunk>();
    public DbSet<AccessToken> AccessTokens => Set<AccessToken>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // SQLite cannot natively ORDER BY DateTimeOffset; binary encoding preserves chronological ordering.
        configurationBuilder.Properties<DateTimeOffset>()
            .HaveConversion<DateTimeOffsetToBinaryConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LlmEndpoint>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Name).IsUnique();
            entity.Property(e => e.Provider).HasConversion<string>();
        });

        modelBuilder.Entity<BotDefinition>(entity =>
        {
            entity.HasKey(b => b.Id);
            entity.HasIndex(b => b.Name).IsUnique();
            entity.Property(b => b.ApprovalPolicy).HasConversion<string>();
            entity.HasOne(b => b.LlmEndpoint)
                .WithMany(e => e.Bots)
                .HasForeignKey(b => b.LlmEndpointId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ChatRoom>(entity =>
        {
            entity.HasKey(r => r.Id);
            entity.HasIndex(r => r.Name);
        });

        modelBuilder.Entity<RoomBot>(entity =>
        {
            entity.HasKey(rb => new { rb.ChatRoomId, rb.BotDefinitionId });
            entity.HasOne(rb => rb.ChatRoom)
                .WithMany(r => r.RoomBots)
                .HasForeignKey(rb => rb.ChatRoomId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(rb => rb.BotDefinition)
                .WithMany(b => b.RoomBots)
                .HasForeignKey(rb => rb.BotDefinitionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.HasKey(m => m.Id);
            entity.HasIndex(m => new { m.ChatRoomId, m.CreatedAt });
            entity.HasOne(m => m.ChatRoom)
                .WithMany(r => r.Messages)
                .HasForeignKey(m => m.ChatRoomId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(m => m.BotDefinition)
                .WithMany()
                .HasForeignKey(m => m.BotDefinitionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RoomMemoryChunk>(entity =>
        {
            entity.HasKey(c => c.Id);
            entity.HasIndex(c => new { c.ChatRoomId, c.CreatedAt });
            entity.HasOne(c => c.ChatRoom)
                .WithMany()
                .HasForeignKey(c => c.ChatRoomId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AuditEntry>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.HasIndex(a => a.CreatedAt);
            entity.HasIndex(a => a.RunId);
        });

        modelBuilder.Entity<PendingApproval>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.HasIndex(a => new { a.ChatRoomId, a.Status });
            entity.HasOne(a => a.ChatRoom)
                .WithMany(r => r.PendingApprovals)
                .HasForeignKey(a => a.ChatRoomId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(a => a.BotDefinition)
                .WithMany()
                .HasForeignKey(a => a.BotDefinitionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<PluginRegistryEntry>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.HasIndex(p => p.Name).IsUnique();
        });

        modelBuilder.Entity<AccessToken>(entity => entity.HasKey(t => t.Id));

        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.HasKey(a => a.Key);
            entity.Property(a => a.Key).IsRequired().HasMaxLength(100);
            entity.Property(a => a.Value).IsRequired().HasMaxLength(500);
        });
    }
}
