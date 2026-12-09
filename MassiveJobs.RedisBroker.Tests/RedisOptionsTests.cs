using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MassiveJobs.RedisBroker.Tests
{
    /// <summary>The startup validation of <see cref="RedisOptions"/>. No Redis needed.</summary>
    [TestClass]
    public class RedisOptionsTests
    {
        private static string[] Validate(string connectionString)
        {
            var result = new RedisOptionsValidator().Validate(null, new RedisOptions { ConnectionString = connectionString });
            return result.Failed ? result.Failures.ToArray() : new string[0];
        }

        [TestMethod]
        public void No_connection_string_is_localhost()
        {
            Assert.IsEmpty(Validate(null));
            Assert.AreEqual("localhost:6379", new RedisOptions().GetConfiguration().EndPoints.Single().ToString().Replace("Unspecified/", ""));
        }

        [TestMethod]
        [DataRow("localhost")]
        [DataRow("redis-1:6379,redis-2:6379,password=secret,ssl=true,abortConnect=false")]
        [DataRow("localhost:6380,user=app,password=p,sslHost=redis.example.com,connectTimeout=2000")]
        public void A_StackExchange_Redis_configuration_string_is_valid(string connectionString)
        {
            Assert.IsEmpty(Validate(connectionString));
        }

        [TestMethod]
        public void An_empty_connection_string_is_refused()
        {
            StringAssert.Contains(Validate(" ").Single(), "empty");
        }

        [TestMethod]
        public void A_connection_string_without_a_host_is_refused()
        {
            StringAssert.Contains(Validate("password=secret").Single(), "no host");
        }

        [TestMethod]
        [DataRow("localhost:6379,password=secret,nonsense=1")]
        [DataRow("localhost:6379,password=secret,connectTimeout=soon")]
        public void A_bad_option_is_refused_without_showing_the_connection_string(string connectionString)
        {
            var error = Validate(connectionString).Single();

            StringAssert.Contains(error, "isn't a StackExchange.Redis configuration string");
            Assert.DoesNotContain("secret", error);
        }
    }
}
