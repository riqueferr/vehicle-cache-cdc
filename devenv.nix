{ pkgs, config, ... }:
{
  # Everything the just recipes run. `just` itself is a host prerequisite (SPEC-0001).
  packages = [
    pkgs.dotnetCorePackages.sdk_10_0
    pkgs.kind
    pkgs.kubectl
    pkgs.devspace
    pkgs.postgresql_17
    pkgs.valkey
    pkgs.jq
    pkgs.openssl
  ];

  # Project kubeconfig: the user's ~/.kube/config is never touched.
  env.KUBECONFIG = "${config.devenv.root}/.devenv/kubeconfig";
  env.DOTNET_CLI_TELEMETRY_OPTOUT = "1";
}
