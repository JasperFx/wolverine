#!/usr/bin/env bash
# GH-6282: regenerate the OpenAPI document and the Kiota client in OrdersApi.Client from OrdersApi.
#
# The document comes from Wolverine.Http's "openapi" command, which writes it without starting the host. It is the
# net11.0 document: that is the one with the endpoint that returns a C# union. Kiota is pinned as a local tool in
# .config/dotnet-tools.json; "dotnet tool restore" installs it.
#
# OrdersApi.Tests checks that the committed openapi.json is still what OrdersApi describes, so run this after
# changing an endpoint and commit both the document and the generated client.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$here"

dotnet tool restore

# begin-snippet: sample_generate_the_kiota_client
# The OpenAPI document, from Wolverine.Http's "openapi" command. The host is never started
ASPNETCORE_ENVIRONMENT=Development dotnet run --project OrdersApi -f net11.0 --no-launch-profile -- \
    openapi --output "$here/OrdersApi.Client/openapi.json"

# The client, from the document
cd OrdersApi.Client
dotnet kiota generate \
    --language CSharp \
    --openapi openapi.json \
    --class-name OrdersClient \
    --namespace-name OrdersApi.Client \
    --output Generated \
    --exclude-backward-compatible \
    --clean-output
# end-snippet
rm -f Generated/.kiota.log
