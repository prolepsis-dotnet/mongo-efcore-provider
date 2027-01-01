/* Copyright 2023-present MongoDB Inc.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 * http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using MongoDB.EntityFrameworkCore.SpecificationTests.Utilities;

namespace MongoDB.EntityFrameworkCore.SpecificationTests;

public class TestMqlLoggerFactoryTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void Skip_MQL_assertions_variable_parses(string? value, bool expected)
        => Assert.Equal(expected, TestMqlLoggerFactory.ParseSkipMqlAssertions(value));

    [Theory]
    [InlineData("true")]
    [InlineData("yes")]
    [InlineData("2")]
    [InlineData(" 1")]
    public void Unrecognised_skip_MQL_assertions_value_throws(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => TestMqlLoggerFactory.ParseSkipMqlAssertions(value));
        Assert.Contains("MONGODB_EF_SKIP_MQL_ASSERTIONS", ex.Message);
    }
}
