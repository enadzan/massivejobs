using System;
using System.Linq;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using MassiveJobs.Core;

namespace MassiveJobs.RabbitMqBroker.Tests
{
    /// <summary>
    /// Connection settings: the connection string, the defaults, and validation. No broker needed.
    /// </summary>
    [TestClass]
    public class RabbitMqSettingsTests
    {
        [TestCleanup]
        public void TestCleanup()
        {
            MassiveJobsMediator.Deinitialize();
        }

        [TestMethod]
        public void A_connection_string_sets_the_whole_connection()
        {
            var factory = RabbitMqMessageBroker.CreateConnectionFactory(new RabbitMqSettings
            {
                ConnectionString = "amqps://shop:p%40ss%2Fword@rabbit.example.com:5673/shop%2Fjobs"
            });

            Assert.AreEqual("rabbit.example.com", factory.HostName);
            Assert.AreEqual(5673, factory.Port);
            Assert.AreEqual("shop", factory.UserName);
            Assert.AreEqual("p@ss/word", factory.Password, "percent-encoded characters are decoded");
            Assert.AreEqual("shop/jobs", factory.VirtualHost);
            Assert.IsTrue(factory.Ssl.Enabled, "amqps is TLS");
            Assert.AreEqual("rabbit.example.com", factory.Ssl.ServerName);
        }

        [TestMethod]
        public void Without_settings_it_connects_to_localhost_as_guest()
        {
            var factory = RabbitMqMessageBroker.CreateConnectionFactory(new RabbitMqSettings());

            Assert.AreEqual("guest", factory.UserName);
            Assert.AreEqual("guest", factory.Password);
            Assert.AreEqual("/", factory.VirtualHost);
            Assert.IsFalse(factory.Ssl.Enabled);
        }

        [TestMethod]
        public void Valid_settings_pass()
        {
            var validator = new RabbitMqSettingsValidator();

            Assert.IsTrue(validator.Validate(null, new RabbitMqSettings()).Succeeded);
            Assert.IsTrue(validator.Validate(null, new RabbitMqSettings { ConnectionString = "amqp://localhost" }).Succeeded);
            Assert.IsTrue(validator.Validate(null, new RabbitMqSettings
            {
                ConnectionString = "amqps://u:p@host/vh", SslClientCertPath = "client.pfx"
            }).Succeeded, "a client certificate goes with amqps");
            Assert.IsTrue(validator.Validate(null, new RabbitMqSettings
            {
                HostNames = new[] { "node1", "node2" }, Port = 5672, Username = "u", Password = "p", VirtualHost = "vh"
            }).Succeeded);
        }

        [TestMethod]
        public void Invalid_settings_fail_with_every_problem_and_without_the_password()
        {
            var validator = new RabbitMqSettingsValidator();

            string[] Errors(RabbitMqSettings settings) => validator.Validate(null, settings).Failures?.ToArray() ?? Array.Empty<string>();

            var mixed = Errors(new RabbitMqSettings { ConnectionString = "amqp://u:secret@host", Username = "u", SslEnabled = true });
            Assert.AreEqual(1, mixed.Length, string.Join("; ", mixed));
            StringAssert.Contains(mixed[0], "Username");
            StringAssert.Contains(mixed[0], "SslEnabled");

            var notAmqp = Errors(new RabbitMqSettings { ConnectionString = "http://u:secret@host", Port = 70000 });
            Assert.AreEqual(3, notAmqp.Length, "not AMQP, a port as well, and out of range: " + string.Join("; ", notAmqp));
            Assert.IsFalse(notAmqp.Any(e => e.Contains("secret")), "the connection string isn't in the message");

            Assert.AreEqual(1, Errors(new RabbitMqSettings { HostNames = new[] { "node1", " " } }).Length);
            Assert.AreEqual(1, Errors(new RabbitMqSettings { SslClientCertPath = "client.pfx" }).Length, "a client certificate without TLS");
        }

        [TestMethod]
        public void Invalid_settings_fail_at_startup()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMassiveJobs().UseRabbitMq(o => o.ConnectionString = "not a uri");

            using (var provider = services.BuildServiceProvider())
            {
                var ex = Assert.ThrowsExactly<OptionsValidationException>(() => MassiveJobsMediator.Initialize(provider));
                StringAssert.Contains(ex.Message, "ConnectionString");
            }
        }
    }
}
