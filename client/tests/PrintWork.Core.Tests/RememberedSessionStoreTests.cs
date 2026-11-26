using System;
using System.IO;
using System.Text;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class RememberedSessionStoreTests
    {
        private static readonly Guid DeploymentId = new("12345678-1234-4234-8234-123456789abc");

        [Theory]
        [InlineData("operator")]
        [InlineData("coordinator")]
        [InlineData("manager")]
        public void OnlyOptInPersistsEncryptedSessionAndExplicitOptOutClearsIt(string role)
        {
            using var temp = new TempDirScope();
            var config = new LocalConfigStore(temp.Path);
            var store = new RememberedSessionStore(config);
            var saved = new RememberedSession
            {
                Session = new PersistedSession
                {
                    Token = "synthetic-test-token",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
                    Actor = new ActorInfo { Username = "operator-test", RoleCode = role },
                },
                DeploymentId = DeploymentId,
                SessionId = 42,
                CanonicalUsername = "operator-test",
            };

            Assert.Null(store.Load());
            store.Save(saved);
            var blobPath = Path.Combine(temp.Path, "remembered_session.dpapi");
            Assert.DoesNotContain(saved.Session.Token, Encoding.UTF8.GetString(File.ReadAllBytes(blobPath)));
            var restored = Assert.IsType<RememberedSession>(new RememberedSessionStore(config).Load());
            Assert.Equal(saved.Session.Token, restored.Session.Token);
            Assert.Equal(role, restored.Session.Actor.RoleCode);
            Assert.Equal(42, restored.SessionId);
            Assert.Equal(DeploymentId, restored.DeploymentId);
            Assert.Equal("operator-test", restored.CanonicalUsername);
            store.Clear();
            Assert.False(File.Exists(blobPath));
            Assert.Null(store.Load());
        }

        [Fact]
        public void LegacySessionCleanupLeavesUnidentifiedOfflineWorkUntouched()
        {
            using var temp = new TempDirScope();
            string legacyIndex = Path.Combine(temp.Path, "last_operator_session.txt");
            string legacySession = Path.Combine(temp.Path, "session_operator-test.dpapi");
            string legacyOutbox = Path.Combine(temp.Path, "offline_outbox_operator-test.json");
            File.WriteAllText(legacyIndex, "fixture");
            File.WriteAllText(legacySession, "fixture");
            File.WriteAllText(legacyOutbox, "retain this");

            new RememberedSessionStore(new LocalConfigStore(temp.Path)).CleanupLegacySessions();

            Assert.False(File.Exists(legacyIndex));
            Assert.False(File.Exists(legacySession));
            Assert.Equal("retain this", File.ReadAllText(legacyOutbox));
        }
    }
}
