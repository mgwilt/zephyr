#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
configuration="${1:-release}"
feed="$root/artifacts/package/$configuration"
mkdir -p "$root/artifacts"
work="$(mktemp -d "$root/artifacts/pack test.XXXXXXXX")"
cleanup_package_test() {
    local status=$?
    if [[ $status -eq 0 && "$work" == "$root/artifacts/pack test."* ]]; then
        cd "$root"
        rm -rf -- "$work"
    else
        printf 'Package test files retained in %s\n' "$work" >&2
    fi
}
trap cleanup_package_test EXIT
cd "$work"

# Exercise a real NuGet consumer without monorepo project references or global installs.
printf '<Project />\n' > Directory.Build.props
printf '<Project />\n' > Directory.Build.targets
printf '<Project />\n' > Directory.Packages.props
printf '<configuration><packageSources><clear/><add key="local" value="%s"/></packageSources></configuration>\n' "$feed" > NuGet.config
export NUGET_PACKAGES="$work/.packages"
cat > Consumer.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ZephyrReportFile>verification.json</ZephyrReportFile>
    <ZephyrEvidenceFile>build.proof.json</ZephyrEvidenceFile>
    <ZephyrCertificateFile>build certificate.json</ZephyrCertificateFile>
    <UseSharedCompilation>false</UseSharedCompilation>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Zephyr.Sdk" Version="0.1.0" />
  </ItemGroup>
</Project>
EOF

cp "$root/examples/CheckedBoundary/Reservations.zcs" "$root/examples/CheckedBoundary/Program.cs" .
# Exercise the packaged analyzer on ordinary C# as well as generated .zcs
# sources. A nullable caller must compile with warnings treated as errors.
cat > Packet.cs <<'EOF'
#nullable enable
using Zephyr;
using static Zephyr.Contract;

internal static partial class Packet
{
    [Verified, CheckedEntryPoint, NoAlloc, Total, Pure]
    private static int Read(byte[]? data)
    {
        Ensures(Result<int>() == (data != null && data.Length == 2 && data[0] == 1 ? data[1] : -1));
        return data is [1, var id] ? id : -1;
    }

    public static int Missing() => ReadChecked(null);

    [Verified, NoAlloc, Total, Pure]
    public static byte Cost(byte tool, byte publish)
    {
        Ensures(Result<byte>() == (tool == 1 ? 2 : tool == 2 ? publish : 0));
        System.ReadOnlySpan<byte> defaults = [0, 2];
        System.Span<byte> costs = [defaults[0], defaults[1], publish];
        return tool < costs.Length ? costs[tool] : (byte)0;
    }
}
EOF
dotnet build -c Release -m:1 --nologo
dotnet bin/Release/net10.0/Consumer.dll
grep -Fq '"success": true' verification.json

dotnet tool install Zephyr.CommandLine --version 0.1.0 --tool-path "$work/tool" --configfile "$work/NuGet.config"
dotnet tool install Zephyr.ProofChecker --version 0.1.0 --tool-path "$work/tool" --configfile "$work/NuGet.config"
"$work/tool/zephyr" replay --build-request obj/Release/net10.0/zephyr/inputs.txt --il \
    --binary obj/Release/net10.0/Consumer.dll --evidence build.proof.json --certificate "build certificate.json"
"$work/tool/zephyr-check" build.proof.json "build certificate.json" --binary bin/Release/net10.0/Consumer.dll

if dotnet build -c Release --no-restore -m:1 --nologo -p:ZephyrEvidenceFile= > missing.log 2>&1; then
    echo "The SDK accepted a certificate path without an evidence archive." >&2
    exit 1
fi
grep -Fq 'ZephyrCertificateFile requires ZephyrEvidenceFile' missing.log || { cat missing.log; exit 1; }

# A changed postcondition must break a normal incremental build even without analyzers.
sed 's/result == available - requested/result == available/' Reservations.zcs > Reservation.tmp
mv Reservation.tmp Reservations.zcs
if dotnet build -c Release --no-restore -m:1 --nologo -p:RunAnalyzers=false > rejected.log 2>&1; then
    echo "A broken consumer passed verification." >&2
    exit 1
fi
grep -Fq 'ZPH2001' rejected.log || { cat rejected.log; exit 1; }
grep -Fq '"success": false' verification.json

"$work/tool/zephyr" verify "$root/examples/AgentWorkflow/Repair.zcs" --il --lock "$root/examples/AgentWorkflow/contracts.lock.json" \
    --format agent --report policy.json > agent.json
grep -Fq '"schema":"zephyr.agent/v1"' agent.json
grep -Fq '"schema": "zephyr.verification/v1"' policy.json

# A wider policy is reviewed against the old lock. Require the installed
# tools to agree on both versions and on the replacement that will ship.
upgrade="$root/examples/AgentUpgrade"
review=("$upgrade/Reviewed.zcs" "$upgrade/Expanded.zcs" --all --lock "$upgrade/contracts.lock.json"
        --evidence "upgrade.proof.json" --certificate "upgrade.rup.json")
"$work/tool/zephyr" refine "${review[@]}" -o "Upgrade.dll" --report upgrade.json
"$work/tool/zephyr" replay --refine "${review[@]}" --binary "Upgrade.dll"
"$work/tool/zephyr-check" upgrade.proof.json upgrade.rup.json --lock "$upgrade/contracts.lock.json" \
    --binary "Upgrade.dll" --json > upgrade.checked.json
grep -Fq '"reviewKind":"refine"' upgrade.checked.json

dotnet tool install Zephyr.Mcp --version 0.1.0 --tool-path "$work/tool" --configfile "$work/NuGet.config"
dotnet "$root/artifacts/bin/AgentClient/$configuration/AgentClient.dll" "$work/tool/zephyr-mcp"

# Build the example as a standalone consumer of the packaged SDK.
build_policy_consumer() {
    local project="$1" folder="$2"
    local source="$root/examples/$project"
    mkdir -p "$folder/Policy"
    cp "$source"/*.cs "$source/contracts.lock.json" "$folder/"
    cp "$source"/Policy/*.zcs "$folder/Policy/"
    # Keep MSBuild property names literal for evaluation in the consumer.
    # shellcheck disable=SC2016
    sed -e 's|<Import Project=.*|<ItemGroup><PackageReference Include="Zephyr.Sdk" Version="0.1.0" /></ItemGroup>|' \
        -e 's|$(ArtifactsPath)|$(MSBuildProjectDirectory)|g' \
        -e 's|<OutputType>|<TargetFramework>net10.0</TargetFramework><UseSharedCompilation>false</UseSharedCompilation><OutputType>|' \
        "$source/$project.csproj" > "$folder/$project.csproj"
    dotnet build "$folder" -c Release -m:1 --nologo
}

# Check the native package's actual object, generated interop and review lock.
build_policy_consumer AgentCertificates claims
claim=claims/obj/Release/net10.0/zephyr-native/AgentCertificates.native
"$work/tool/zephyr-check" claims/reports/claim-Release.proof.json claims/reports/claim-Release.rup.json \
    --binary "$claim.o" --bindings "$claim.g.cs" --lock claims/contracts.lock.json
dotnet claims/bin/Release/net10.0/AgentCertificates.dll

# A separate managed project needs a complete witness for its quantified
# precondition. Check the DLL and model using only the installed tools.
build_policy_consumer AgentPlan plan
"$work/tool/zephyr-check" plan/reports/plan-Release.proof.json plan/reports/plan-Release.rup.json \
    --binary plan/bin/Release/net10.0/AgentPlan.dll --lock plan/contracts.lock.json --json > plan/checked.json
grep -Fq '"quantifiedDomains":1' plan/checked.json
dotnet plan/bin/Release/net10.0/AgentPlan.dll

# This consumer has two host files and a verified kernel using span searches.
build_policy_consumer AgentInbox inbox
"$work/tool/zephyr-check" inbox/reports/inbox-Release.proof.json inbox/reports/inbox-Release.rup.json \
    --binary inbox/bin/Release/net10.0/AgentInbox.dll --lock inbox/contracts.lock.json
dotnet inbox/bin/Release/net10.0/AgentInbox.dll

# Feed a real record through the published SDK consumer. Only public fields
# may reach stdout. Reject malformed inputs without printing their contents.
build_policy_consumer AgentTelemetry telemetry
dashboard=telemetry/bin/Release/net10.0/AgentTelemetry.dll
"$work/tool/zephyr-check" telemetry/reports/telemetry-Release.proof.json telemetry/reports/telemetry-Release.rup.json \
    --binary "$dashboard" --lock telemetry/contracts.lock.json
dotnet "$dashboard"
event='{"requestId":42,"bytes":1024,"tool":1,"allowed":true,"succeeded":false}'
sample="$(printf '%s' "$event" | dotnet "$dashboard" --stdin)"
printf '%s\n' "$sample" | grep -Eq '^\{"category":1,"sizeBand":2,"succeeded":false,"color":[1-7]\}$'
other='{"requestId":0,"bytes":8191,"tool":1,"allowed":true,"succeeded":false}'
test "$sample" = "$(printf '%s' "$other" | dotnet "$dashboard" --stdin)"
if printf '%s' '{"requestId":42,"private":"extra"}' | dotnet "$dashboard" --stdin >out.txt 2>error.txt; then
    echo "The dashboard accepted a malformed completion." >&2
    exit 1
fi
test ! -s out.txt
test "$(cat error.txt)" = 'Invalid completion.'

# Verify a second assembly using the actual ProjectReference implementation.
# A successful publication must not ship the companion's source text.
mkdir -p libraries/{Policy,Runner}
cat > libraries/Directory.Build.props <<'EOF'
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <UseSharedCompilation>false</UseSharedCompilation>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Zephyr.Sdk" Version="0.1.0" />
  </ItemGroup>
</Project>
EOF
for project in Policy Runner; do
    source="$root/examples/AgentLibraries/$project"
    destination="libraries/$project"
    cp "$source"/*.zcs "$destination/"
    # shellcheck disable=SC2016
    sed -e '/<Import Project=/d' -e 's|$(ArtifactsPath)|$(MSBuildProjectDirectory)|' \
        "$source/Agent$project.csproj" > "$destination/Agent$project.csproj"
done
cp "$root"/examples/AgentLibraries/Runner/{Program.cs,contracts.lock.json} libraries/Runner/
dotnet publish libraries/Runner -c Release -m:1 --nologo --output libraries/published
dotnet libraries/published/AgentRunner.dll
test -e libraries/Policy/bin/Release/net10.0/AgentPolicy.dll.zephyr.json
test ! -e libraries/published/AgentPolicy.dll.zephyr.json
grep -Fq '[AgentPolicy]AgentPolicy.ToolBudget.Debit' libraries/Runner/reports/agent-libraries-Release.json
sed 's/if (!ToolBudget.CanRun(approved, remaining, requested))/if (requested > remaining)/' \
    libraries/Runner/Reservations.zcs > libraries/Runner/Broken.tmp
mv libraries/Runner/Broken.tmp libraries/Runner/Reservations.zcs
if dotnet build libraries/Runner -c Release -m:1 --no-restore --nologo -p:RunAnalyzers=false > libraries/rejected.log 2>&1; then
    echo "A caller without an approval guard passed verification." >&2
    exit 1
fi
grep -Fq 'ZPH2002' libraries/rejected.log || { cat libraries/rejected.log; exit 1; }

# Build a separate native application against the package alone. Test the
# published application so an intermediate library cannot satisfy the loader.
mkdir native
cd native
cat > Native.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <CheckForOverflowUnderflow>true</CheckForOverflowUnderflow>
    <ZephyrMode>Native</ZephyrMode>
    <ZephyrNativeTarget Condition="'$(NETCoreSdkRuntimeIdentifier)' != 'osx-arm64' and '$(NETCoreSdkRuntimeIdentifier)' != 'linux-x64'">linux-arm64</ZephyrNativeTarget>
    <ZephyrReportFile>verification.json</ZephyrReportFile>
    <ZephyrEvidenceFile>native.proof.json</ZephyrEvidenceFile>
    <UseSharedCompilation>false</UseSharedCompilation>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Zephyr.Sdk" Version="0.1.0" />
    <ZephyrNativeCompile Include="examples/**/*.zcs" />
  </ItemGroup>
</Project>
EOF
# Preserve the layout relative to NativeClient. Unrelated kernels can have
# the same filename, such as AgentInbox and NativeBuffers' Records.zcs.
cat > "$work/StageNativeInputs.targets" <<'EOF'
<Project>
  <Target Name="StageNativeInputs">
    <Copy SourceFiles="Program.cs" DestinationFolder="$(StageDirectory)" />
    <Copy SourceFiles="@(ZephyrNativeCompile)"
          DestinationFiles="@(ZephyrNativeCompile->'$(StageDirectory)/examples/NativeClient/%(Identity)')" />
  </Target>
</Project>
EOF
dotnet msbuild "$root/examples/NativeClient/NativeClient.csproj" -nologo -m:1 -t:StageNativeInputs \
    "-p:CustomAfterMicrosoftCommonTargets=$work/StageNativeInputs.targets" "-p:StageDirectory=$PWD"
dotnet publish Native.csproj -c Release -m:1 --nologo --output published
dotnet published/Native.dll
test ! -e published/zephyr.dll
test ! -e published/zephyr.runtimeconfig.json
grep -Fq '"success": true' verification.json
prefix=obj/Release/net10.0/zephyr-native/Native.native
target=linux-arm64
if [[ "$(uname -s)-$(uname -m)" == Darwin-arm64 ]]; then
    target=osx-arm64
elif [[ "$(uname -s)-$(uname -m)" == Linux-x86_64 ]]; then
    target=linux-x64
fi
replay=(./examples --checked --all --target "$target" --binary "$prefix.o"
        --bindings "$prefix.g.cs" --evidence native.proof.json)
if [[ -n "${ZephyrTimeout:-}" ]]; then
    replay+=(--timeout "$ZephyrTimeout")
fi
"$work/tool/zephyr" replay "${replay[@]}"
channels=examples/NativeClient/Channels.zcs
sed 's/ensures result == next;/ensures result != next;/' "$channels" > Channels.tmp
mv Channels.tmp "$channels"
if dotnet build Native.csproj -c Release --no-restore -m:1 --nologo -p:RunAnalyzers=false > rejected.log 2>&1; then
    echo "A broken native contract passed verification." >&2
    exit 1
fi
grep -Fq 'ZPH2001' rejected.log || { cat rejected.log; exit 1; }
grep -Fq '"success": false' verification.json
echo "Package checks passed."
