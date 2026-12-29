"""One-time ECS cutover. Uses the runner's AWS CLI and the existing service configuration."""
import json
import os
import re
import signal
import subprocess
import sys
import time


class AwsError(RuntimeError):
    pass


def aws(service, operation, /, **params):
    result = subprocess.run(
        ["aws", service, operation, "--output", "json", "--no-cli-pager",
         "--cli-input-json", json.dumps(params)], text=True, capture_output=True,
    )
    if result.returncode:
        raise AwsError(f"{service} {operation}: {result.stderr.strip()}")
    return json.loads(result.stdout or "{}")


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def wait_for(check, description, seconds=600):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        value = check()
        if value:
            return value
        time.sleep(10)
    raise TimeoutError(f"Timed out waiting for {description}")


class Cutover:
    def __init__(self, project, env):
        require(project and env in ("beta", "staging", "prod"), "Invalid deployment target")
        self.cluster = f"{project}-{env}-cluster"
        self.service = f"{project}-{env}-portfolio-api"
        self.table = f"{project}-portfolio-{env}-data"
        self.repo = f"{env}-{project}-portfolio-api"
        self.scaling = dict(ServiceNamespace="ecs", ScalableDimension="ecs:service:DesiredCount")
        self.resource = f"service/{self.cluster}/{self.service}"
        self.task_in_flight = False

    def marker(self, allow_missing_table=False):
        try:
            result = aws("dynamodb", "get-item", TableName=self.table, ConsistentRead=True,
                         Key={"PK": {"S": "STORE"}, "SK": {"S": "META"}})
        except AwsError as exc:
            if allow_missing_table and "ResourceNotFoundException" in str(exc):
                return None
            raise
        return result.get("Item")

    def stable(self, count=None):
        result = aws("ecs", "describe-services", cluster=self.cluster, services=[self.service])
        require(not result.get("failures") and result.get("services"), "Existing ECS service required")
        service = result["services"][0]
        if (len(service["deployments"]) != 1 or service["pendingCount"] or
                service["runningCount"] != service["desiredCount"] or
                (count is not None and service["desiredCount"] != count) or
                service["deployments"][0].get("rolloutState") not in (None, "COMPLETED")):
            return None
        return service

    def latest(self):
        return aws("ecr", "describe-images", repositoryName=self.repo,
                   imageIds=[{"imageTag": "latest"}])["imageDetails"][0]["imageDigest"]

    def running_digests(self, digest):
        # Previous builds can be OCI indexes. ECS may report the platform manifest.
        image, = aws("ecr", "batch-get-image", repositoryName=self.repo,
                     imageIds=[{"imageDigest": digest}])["images"]
        manifests = json.loads(image["imageManifest"]).get("manifests", [])
        return {digest} | {m["digest"] for m in manifests if m.get("platform", {}).get("os") == "linux"}

    def task_arns(self):
        return aws("ecs", "list-tasks", cluster=self.cluster, serviceName=self.service)["taskArns"]

    def tasks(self, arns):
        result = aws("ecs", "describe-tasks", cluster=self.cluster, tasks=arns)
        require(not result.get("failures") and len(result["tasks"]) == len(arns),
                "Could not account for every ECS task")
        return result["tasks"]

    def check_running(self, service, digests):
        arns = self.task_arns()
        require(len(arns) == service["desiredCount"] > 0, "Expected an active, stable API service")
        for task in self.tasks(arns):
            api = next(c for c in task["containers"] if c["name"] == "portfolio-api")
            require(task["lastStatus"] == "RUNNING" and api.get("imageDigest") in digests,
                    "Running API image differs from the expected ECR image")
        return arns

    def preflight(self):
        require(not self.marker(allow_missing_table=True), "Destination already initialized. Do not repeat cutover.")
        service = wait_for(self.stable, "existing API")
        self.check_running(service, self.running_digests(self.latest()))
        print(f"Existing API checked. Destination: {self.table}", flush=True)

    def register(self, service, digest):
        # ECS command overrides cannot change the image. Clone the Terraform definition
        # for the offline tasks only and pin it to the candidate digest.
        definition = aws("ecs", "describe-task-definition",
                         taskDefinition=service["taskDefinition"])["taskDefinition"]
        api, = definition["containerDefinitions"]
        config = {v["name"]: v["value"] for v in api["environment"]}
        require(api["name"] == "portfolio-api" and config.get("PortfolioStorage__TableName") == self.table,
                "The ECS task definition does not target the selected data table")
        repo = aws("ecr", "describe-repositories", repositoryNames=[self.repo])["repositories"][0]["repositoryUri"]
        require(api["image"] == repo + ":latest", "Unexpected ECS repository or tag")
        api["image"] = repo + "@" + digest
        fields = ("networkMode", "requiresCompatibilities", "cpu", "memory", "executionRoleArn",
                  "taskRoleArn", "containerDefinitions", "runtimePlatform", "ephemeralStorage", "volumes")
        request = {k: definition[k] for k in fields if k in definition}
        return aws("ecs", "register-task-definition", family=self.service + "-migration",
                   **request)["taskDefinition"]["taskDefinitionArn"]

    def suspend(self, state):
        aws("application-autoscaling", "register-scalable-target", **self.scaling,
            ResourceId=self.resource, SuspendedState=state)

    def scale(self, count, deploy=False):
        aws("ecs", "update-service", cluster=self.cluster, service=self.service,
            desiredCount=count, forceNewDeployment=deploy)
        return wait_for(lambda: self.stable(count), f"API at {count} tasks")

    def run_task(self, definition, network, command, digest):
        print(f"Starting {command}", flush=True)
        self.task_in_flight = True
        result = aws("ecs", "run-task", cluster=self.cluster, launchType="FARGATE",
                     taskDefinition=definition, networkConfiguration=network, count=1,
                     overrides={"containerOverrides": [{"name": "portfolio-api", "command": [command]}]})
        if result.get("failures") and not result.get("tasks"):
            self.task_in_flight = False
            raise RuntimeError(f"ECS rejected {command}: {result['failures']}")
        task, = result["tasks"]
        arn = task["taskArn"]
        print(f"{command}: {arn}", flush=True)

        def stopped():
            current = self.tasks([arn])[0]
            return current if current["lastStatus"] == "STOPPED" else None

        final = wait_for(stopped, command, seconds=900)
        self.task_in_flight = False
        api = next(c for c in final["containers"] if c["name"] == "portfolio-api")
        require(api.get("imageDigest") == digest and api.get("exitCode") == 0,
                f"{command} failed: exit {api.get('exitCode')}, {final.get('stoppedReason')}. Check ECS logs.")

    def migrate(self, digest):
        require(re.fullmatch(r"sha256:[0-9a-f]{64}", digest), "Missing API image digest")
        require(not self.marker(), "Destination already initialized. Do not repeat cutover.")
        service = wait_for(self.stable, "Terraform service deployment")
        original = self.latest()
        require(original != digest, "Candidate is already tagged latest. Check the current deployment.")
        arns = self.check_running(service, self.running_digests(original))
        count = service["desiredCount"]
        target, = aws("application-autoscaling", "describe-scalable-targets", **self.scaling,
                      ResourceIds=[self.resource])["ScalableTargets"]
        previous = target["SuspendedState"]
        image, = aws("ecr", "batch-get-image", repositoryName=self.repo,
                     imageIds=[{"imageDigest": digest}])["images"]
        definition = self.register(service, digest)
        print(f"Previous digest {original}, desired count {count}, scaling {previous}", flush=True)
        restore_scaling = False
        try:
            self.suspend({"DynamicScalingInSuspended": True, "DynamicScalingOutSuspended": True,
                          "ScheduledScalingSuspended": True})
            self.scale(0)
            # A draining task can still write even after its desired state becomes STOPPED.
            wait_for(lambda: all(t["lastStatus"] == "STOPPED" for t in self.tasks(arns)),
                     "legacy writers to exit")
            require(not self.task_arns() and not self.marker(), "Writer or completed migration detected")
            for command in ("--migrate-portfolios", "--verify-portfolios"):
                self.run_task(definition, service["networkConfiguration"], command, digest)
            require(self.marker()["Target"]["S"] == "ready-v1", "Missing readiness marker")
            require(self.latest() == original, "ECR latest changed during migration")
            # Keep Terraform's :latest task definition for subsequent normal deployments.
            aws("ecr", "put-image", repositoryName=self.repo, imageTag="latest",
                imageManifest=image["imageManifest"], imageDigest=digest)
            deployed = self.scale(count, deploy=True)
            self.check_running(deployed, {digest})
            restore_scaling = True
            print(f"Verified API running on {digest}", flush=True)
        except BaseException:
            # Never restart PostgreSQL writers if import status is uncertain or the
            # destination might have accepted new writes.
            if not self.task_in_flight and not self.marker() and self.latest() == original:
                print("Restoring the previous API. Reconcile partial imports before retrying.", flush=True)
                self.scale(count)
                restore_scaling = True
            else:
                print("::error::Cutover needs manual review. Do not restart legacy writers.", flush=True)
            raise
        finally:
            if restore_scaling:
                self.suspend(previous)
            else:
                print("::warning::Check service count and restore the logged scaling settings after recovery.", flush=True)
            aws("ecs", "deregister-task-definition", taskDefinition=definition)


def cancel(signum, frame):
    raise InterruptedError("Workflow cancelled")


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, cancel)
    cutover = Cutover(os.environ["PROJECT_NAME"], os.environ["ENVIRONMENT"])
    if sys.argv[1:] == ["preflight"]:
        cutover.preflight()
    elif sys.argv[1:] == ["migrate"]:
        cutover.migrate(os.environ["IMAGE_DIGEST"])
    else:
        sys.exit("Expected preflight or migrate")
