using System;
using System.Collections.Generic;

using Microsoft.Extensions.Options;

namespace MassiveJobs.RedisBroker
{
    /// <summary>
    /// Checks the connection options when MassiveJobs starts, and reports every problem at once. Never puts the connection
    /// string, nor StackExchange.Redis's message about it, in a message: it can hold a password.
    /// </summary>
    internal sealed class RedisOptionsValidator : IValidateOptions<RedisOptions>
    {
        public ValidateOptionsResult Validate(string? name, RedisOptions options)
        {
            var errors = new List<string>();

            if (options.ConnectionString != null && string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                errors.Add("ConnectionString is empty: leave it unset for localhost:6379");
            }
            else
            {
                try
                {
                    if (options.GetConfiguration().EndPoints.Count == 0) errors.Add("ConnectionString has no host");
                }
                catch (Exception ex) when (ex is ArgumentException || ex is FormatException)
                {
                    errors.Add("ConnectionString isn't a StackExchange.Redis configuration string (host:port,password=…,ssl=true): " +
                        "an unknown option or a value of the wrong type");
                }
            }

            return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
        }
    }
}
