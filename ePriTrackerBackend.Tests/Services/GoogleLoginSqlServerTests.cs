using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Migrations;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Notification;
using Google.Apis.Auth;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;

namespace ePriTrackerBackend.Tests.Services
{
    public sealed class SqlServerFactAttribute : FactAttribute
    {
        public SqlServerFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EPRITRACKER_TEST_SQLSERVER")))
                Skip = "Set EPRITRACKER_TEST_SQLSERVER to a SQL Server master connection with permission to create a temporary database.";
        }
    }

    public class GoogleLoginSqlServerTests
    {
        [SqlServerFact]
        public async Task ConcurrentVerification_ConsumesChallengeOnce()
        {
            var master = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("EPRITRACKER_TEST_SQLSERVER"))
            {
                InitialCatalog = "master"
            };
            string databaseName = "EpriTrackerOtpTest_" + Guid.NewGuid().ToString("N");
            bool created = false;
            await using var connection = new SqlConnection(master.ConnectionString);
            await connection.OpenAsync();
            try
            {
                await using (var create = new SqlCommand($"CREATE DATABASE [{databaseName}] COLLATE Latin1_General_100_CI_AI", connection))
                    await create.ExecuteNonQueryAsync();
                created = true;
                var testConnection = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = databaseName };
                var options = new DbContextOptionsBuilder<ePriTrackerContext>().UseSqlServer(testConnection.ConnectionString).Options;
                var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["JwtSettings:SecretKey"] = "test-secret-key-phai-du-dai-it-nhat-32-byte!!",
                    ["JwtSettings:Issuer"] = "issuer",
                    ["JwtSettings:Audience"] = "audience",
                    ["Authentication:Google:ClientId"] = "client-id"
                }).Build();
                var sender = new RecordingEmail();
                var validator = new Validator();
                await using (var setup = new ePriTrackerContext(options))
                {
                    await setup.Database.EnsureCreatedAsync();
                    await setup.Database.ExecuteSqlRawAsync("DROP TABLE [PasswordSetupChallenge]");
                    var generator = setup.GetService<IMigrationsSqlGenerator>();
                    foreach (var command in generator.Generate(new AddPasswordSetupChallenge().UpOperations))
                        await setup.Database.ExecuteSqlRawAsync(command.CommandText);
                    setup.Role.Add(new Role { RoleName = "user" });
                    setup.Role.Add(new Role { RoleName = "User " });
                    await setup.SaveChangesAsync();
                    var seedSql = new EnsureDefaultUserRole().UpOperations.OfType<SqlOperation>().Single().Sql;
                    await setup.Database.ExecuteSqlRawAsync(seedSql);
                    await setup.Database.ExecuteSqlRawAsync(seedSql);
                    Assert.Equal(3, await setup.Role.CountAsync());
                }

                GoogleLoginResult challenge;
                await using (var start = new ePriTrackerContext(options))
                {
                    var service = new GoogleLoginService(config, start, new JwtTokenService(config), validator, sender, new UserRepository(start));
                    challenge = await service.LoginAsync("token");
                }
                Assert.Equal(GoogleLoginStatus.OtpRequired, challenge.Status);

                async Task<GoogleLoginResult?> Verify()
                {
                    await using var db = new ePriTrackerContext(options);
                    var service = new GoogleLoginService(config, db, new JwtTokenService(config), validator, sender, new UserRepository(db));
                    try
                    {
                        return await service.VerifyAsync(challenge.ChallengeId, sender.Code!);
                    }
                    catch (SqlException ex) when (ex.Number == 1205)
                    {
                        return null;
                    }
                    catch (DbUpdateException ex) when (ex.InnerException is SqlException sql && sql.Number == 1205)
                    {
                        return null;
                    }
                    catch (InvalidOperationException ex) when (ex.InnerException is DbUpdateException update &&
                        update.InnerException is SqlException sql && sql.Number == 1205)
                    {
                        return null;
                    }
                }

                var outcomes = await Task.WhenAll(Verify(), Verify());
                var successful = Assert.Single(outcomes.Where(x => x?.Status == GoogleLoginStatus.Success));
                Assert.False(string.IsNullOrWhiteSpace(successful!.Login.Token));
                Assert.Equal(new[] { "User" }, successful.Login.Roles);
                Assert.All(outcomes, x => Assert.True(x?.Status == GoogleLoginStatus.Success || x?.Status == GoogleLoginStatus.ChallengeExpired || x == null));
                await using var verify = new ePriTrackerContext(options);
                Assert.Equal(1, await verify.User.CountAsync());
                Assert.Equal(1, await verify.UserRole.CountAsync());
                Assert.Equal("User", await verify.UserRole.Select(ur => ur.Role.RoleName).SingleAsync());

                var checkService = new GoogleLoginService(config, verify, new JwtTokenService(config), validator, sender, new UserRepository(verify));
                var repeat = await checkService.LoginAsync("token");
                Assert.Equal(GoogleLoginStatus.Success, repeat.Status);
                Assert.False(string.IsNullOrWhiteSpace(repeat.Login.Token));
                Assert.Equal(new[] { "User" }, repeat.Login.Roles);
                Assert.Equal(1, sender.Count);

                var userId = await verify.User.Select(u => u.UserId).SingleAsync();
                var passwordEmail = new PasswordEmail();
                PasswordSetupResult passwordChallenge;
                await using (var setupContext = new ePriTrackerContext(options))
                {
                    var setupService = new PasswordSetupService(setupContext, new PasswordService(), passwordEmail, config);
                    passwordChallenge = await setupService.StartAsync(userId);
                }
                Assert.Equal(PasswordSetupStatus.OtpRequired, passwordChallenge.Status);

                async Task<PasswordSetupStatus?> AddPassword(string password)
                {
                    await using var db = new ePriTrackerContext(options);
                    var service = new PasswordSetupService(db, new PasswordService(), passwordEmail, config);
                    try
                    {
                        return (await service.VerifyAsync(userId, passwordChallenge.ChallengeId, passwordEmail.Code!, password)).Status;
                    }
                    catch (SqlException ex) when (ex.Number == 1205)
                    {
                        return null;
                    }
                    catch (DbUpdateException ex) when (ex.InnerException is SqlException sql && sql.Number == 1205)
                    {
                        return null;
                    }
                    catch (InvalidOperationException ex) when (ex.InnerException is DbUpdateException update &&
                        update.InnerException is SqlException sql && sql.Number == 1205)
                    {
                        return null;
                    }
                }

                var passwordOutcomes = await Task.WhenAll(AddPassword("FirstPassword123"), AddPassword("SecondPassword123"));
                Assert.Single(passwordOutcomes.Where(x => x == PasswordSetupStatus.Success));
                Assert.All(passwordOutcomes, x => Assert.True(x == PasswordSetupStatus.Success || x == PasswordSetupStatus.AlreadyHasPassword || x == null));
                await using (var passwordCheck = new ePriTrackerContext(options))
                {
                    var stored = await passwordCheck.User.SingleAsync();
                    var verifier = new PasswordService();
                    var checks = new[] { verifier.Verify(stored, "FirstPassword123"), verifier.Verify(stored, "SecondPassword123") };
                    Assert.Single(checks.Where(x => x != PasswordCheckResult.Failed));
                    Assert.True((await passwordCheck.PasswordSetupChallenge.SingleAsync()).Consumed);
                }

                validator.Subject = "subject ";
                Assert.Equal(GoogleLoginStatus.Conflict, (await checkService.LoginAsync("token")).Status);
                validator.Subject = "different-subject";
                validator.Email = "góogle@example.com";
                Assert.Equal(GoogleLoginStatus.Conflict, (await checkService.LoginAsync("token")).Status);
            }
            finally
            {
                if (created)
                {
                    SqlConnection.ClearAllPools();
                    await using var drop = new SqlCommand($"ALTER DATABASE [{databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{databaseName}];", connection);
                    await drop.ExecuteNonQueryAsync();
                }
            }
        }

        private sealed class RecordingEmail : IVerificationEmailSender
        {
            public string? Code { get; private set; }
            public int Count { get; private set; }
            public Task SendVerificationCodeAsync(string recipientEmail, string code)
            {
                Code = code;
                Count++;
                return Task.CompletedTask;
            }
        }

        private sealed class Validator : IGoogleCredentialValidator
        {
            public string Subject { get; set; } = "subject";
            public string Email { get; set; } = "google@example.com";
            public Task<GoogleJsonWebSignature.Payload> ValidateAsync(string credential, string clientId)
                => Task.FromResult(new GoogleJsonWebSignature.Payload
                {
                    Subject = Subject, Email = Email, EmailVerified = true
                });
        }

        private sealed class PasswordEmail : IPasswordSetupEmailSender
        {
            public string? Code { get; private set; }
            public Task SendPasswordSetupCodeAsync(string recipientEmail, string code)
            {
                Code = code;
                return Task.CompletedTask;
            }
        }
    }
}
