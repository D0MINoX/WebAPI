using Microsoft.EntityFrameworkCore;
using WebAPI.Models;

namespace WebAPI.Data
{
    /// <summary>
    /// Główny kontekst bazy danych Entity Framework Core dla systemu „Różańcowy Szlak”.
    /// Udostępnia zbiory encji (<see cref="DbSet{TEntity}"/>) oraz definiuje relacje i reguły usuwania kaskadowego w MySQL.
    /// </summary>
    public class ApplicationDbContext : DbContext
    {
        /// <summary>
        /// Inicjalizuje nową instancję kontekstu <see cref="ApplicationDbContext"/> z przekazanymi opcjami połączenia.
        /// </summary>
        /// <param name="options">Skonfigurowane opcje kontekstu EF Core (m.in. dostawca Pomelo MySQL i connection string).</param>
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
        }

        public DbSet<User> Users { get; set; }
        public DbSet<Meditation> Meditations { get; set; }
        public DbSet<Rosary> Rosary { get; set; }
        public DbSet<UsersRosary> UsersRosary { get; set; }
        public DbSet<RosaryMessages> RosaryMessages { get; set; }
        public DbSet<Parish> Parishes { get; set; }
        public DbSet<ParishIntention> ParishIntentions { get; set; }
        public DbSet<PapalIntention> PapalIntentions { get; set; }
        public DbSet<ExternalMember> ExternalMembers { get; set; }
        public DbSet<UserConsent> UserConsents { get; set; }
        public DbSet<ErrorReport> ErrorReports { get; set; }
        public DbSet<UserDeviceToken> UserDeviceTokens { get; set; }
        public DbSet<LeaderChatMessage> LeaderChatMessages { get; set; }

        /// <summary>
        /// Konfiguruje mapowanie encji na tabele bazy danych MySQL, klucze obce w tabeli łączącej <c>UsersRosary</c>
        /// oraz reguły kaskadowego usuwania powiązań i ochrony parafii przed przypadkowym usunięciem.
        /// </summary>
        /// <param name="modelBuilder">Kreator modelu EF Core służący do definiowania schematu encji i relacji.</param>
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<User>(entity =>
            {
                entity.Property(u => u.Username)
                    .HasMaxLength(200);
                entity.HasIndex(u => u.Username)
                    .IsUnique();
            });

            modelBuilder.Entity<UserConsent>()
                .ToTable("user_consents");

            modelBuilder.Entity<UsersRosary>()
                .HasIndex(ur => new { ur.UserId, ur.RosaryId })
                .IsUnique();

            modelBuilder.Entity<UsersRosary>()
                .HasOne(ur => ur.User)
                .WithMany(u => u.UserRosaries)
                .HasForeignKey(ur => ur.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<Rosary>()
                .HasOne(r => r.Parish)
                .WithMany()
                .HasForeignKey(r => r.ParishValue)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<UsersRosary>()
                .HasOne(ur => ur.Rosary)
                .WithMany(r => r.UsersRosary)
                .HasForeignKey(ur => ur.RosaryId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<Parish>(entity =>
            {
                entity.Property(p => p.Intentions)
                    .HasColumnType("longtext");
            });

            modelBuilder.Entity<ParishIntention>(entity =>
            {
                entity.ToTable("ParishIntentions");
                entity.Property(p => p.Content)
                    .HasColumnType("longtext");
                entity.HasIndex(p => new { p.ParishId, p.Month })
                    .IsUnique();
                entity.HasOne(p => p.Parish)
                    .WithMany()
                    .HasForeignKey(p => p.ParishId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PapalIntention>(entity =>
            {
                entity.ToTable("PapalIntentions");
                entity.Property(p => p.Content)
                    .HasColumnType("longtext");
            });

            modelBuilder.Entity<ErrorReport>(entity =>
            {
                entity.Property(e => e.ErrorMessage)
                    .HasColumnType("longtext");
                entity.Property(e => e.UserPhone)
                    .HasMaxLength(32);
                entity.Property(e => e.Status)
                    .HasMaxLength(32);
            });

            modelBuilder.Entity<UserDeviceToken>(entity =>
            {
                entity.ToTable("UserDeviceTokens");
                entity.Property(t => t.Token)
                    .HasMaxLength(512);
                entity.Property(t => t.Platform)
                    .HasMaxLength(32);
                entity.HasIndex(t => t.Token)
                    .IsUnique();
                entity.HasOne(t => t.User)
                    .WithMany()
                    .HasForeignKey(t => t.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<LeaderChatMessage>(entity =>
            {
                entity.ToTable("LeaderChatMessages");
                entity.Property(m => m.AuthorName)
                    .HasMaxLength(200);
                entity.Property(m => m.ParishName)
                    .HasMaxLength(255);
                entity.Property(m => m.MessageBody)
                    .HasColumnType("longtext");
                entity.HasIndex(m => m.CreatedAt);
            });
        }
    }
}
