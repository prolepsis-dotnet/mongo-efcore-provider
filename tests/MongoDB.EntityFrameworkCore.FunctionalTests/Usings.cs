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

global using MongoDB.Whippet;
global using MongoDB.Whippet.Core.Clusters;
global using MongoDB.Whippet.Core.Configuration;
global using MongoDB.Whippet.Core.Connections;
global using MongoDB.Whippet.Core.Events;
global using MongoDB.Whippet.Core.Misc;
global using MongoDB.Whippet.Core.Servers;
global using MongoDB.Whippet.Encryption;
global using MongoDB.Whippet.Search;
global using Xunit;
global using XUnitCollection = Xunit.CollectionAttribute;
global using RuntimeNullableValueMessage = MongoDB.EntityFrameworkCore.Query.RuntimeNullableValueMessage;
global using MongoDB.EntityFrameworkCore.FunctionalTests.Utilities;
