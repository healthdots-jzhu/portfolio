"""Offline cutover checks. No AWS credentials or network access required."""
import unittest
from unittest.mock import patch

import portfolio_cutover as migration

OLD = "sha256:" + "a" * 64
NEW = "sha256:" + "b" * 64
NETWORK = {"awsvpcConfiguration": {"subnets": ["subnet-test"], "assignPublicIp": "ENABLED"}}
SCALING = {"DynamicScalingInSuspended": False, "DynamicScalingOutSuspended": False,
           "ScheduledScalingSuspended": True}


class CutoverTests(unittest.TestCase):
    def setUp(self):
        self.job = migration.Cutover("healthdots", "beta")
        self.digest = OLD
        self.count = 2
        self.marker = None
        self.failure = None
        self.events = []
        self.repo = "example.dkr.ecr.ca-central-1.amazonaws.com/beta-healthdots-portfolio-api"
        self.suspended = SCALING.copy()
        self.mock = patch.object(migration, "aws", side_effect=self.respond)
        self.mock.start()
        self.addCleanup(self.mock.stop)

    def respond(self, service, operation, /, **args):
        if operation == "get-item":
            self.assertEqual(args["TableName"], "healthdots-portfolio-beta-data")
            self.assertTrue(args["ConsistentRead"])
            return {"Item": self.marker} if self.marker else {}
        if operation == "describe-services":
            return {"services": [{"desiredCount": self.count, "runningCount": self.count,
                                  "pendingCount": 0, "deployments": [{"rolloutState": "COMPLETED"}],
                                  "networkConfiguration": NETWORK, "taskDefinition": "api:1"}]}
        if operation == "describe-images":
            return {"imageDetails": [{"imageDigest": self.digest}]}
        if operation == "list-tasks":
            return {"taskArns": [f"api-{i}" for i in range(self.count)]}
        if operation == "describe-tasks":
            def task(arn):
                offline = arn.startswith("--")
                container = {"name": "portfolio-api", "imageDigest": NEW if offline else self.digest}
                if offline:
                    if self.failure == "unknown":
                        raise migration.AwsError("Lost contact with ECS")
                    container["exitCode"] = int(arn == self.failure)
                    if arn == "--migrate-portfolios" and not container["exitCode"]:
                        self.marker = {"Target": {"S": "ready-v1"}}
                return {"lastStatus": "STOPPED" if offline or not self.count else "RUNNING",
                        "containers": [container]}
            return {"tasks": [task(arn) for arn in args["tasks"]]}
        if operation == "describe-scalable-targets":
            return {"ScalableTargets": [{"SuspendedState": self.suspended}]}
        if operation == "register-scalable-target":
            self.suspended = args["SuspendedState"]
        elif operation == "describe-task-definition":
            return {"taskDefinition": {"containerDefinitions": [{
                "name": "portfolio-api", "image": self.repo + ":latest",
                "environment": [{"name": "PortfolioStorage__TableName", "value": self.job.table}],
                "secrets": [{"name": "ConnectionStrings__Postgres", "valueFrom": "secret-arn"}]
            }]}}
        elif operation == "describe-repositories":
            return {"repositories": [{"repositoryUri": self.repo}]}
        elif operation == "register-task-definition":
            api, = args["containerDefinitions"]
            self.assertEqual(api["image"], self.repo + "@" + NEW)
            self.assertEqual(api["secrets"][0]["valueFrom"], "secret-arn")
            return {"taskDefinition": {"taskDefinitionArn": "migration:1"}}
        elif operation == "deregister-task-definition":
            self.assertEqual(args["taskDefinition"], "migration:1")
        elif operation == "batch-get-image":
            return {"images": [{"imageManifest": "{}"}]}
        elif operation == "put-image":
            self.digest = args["imageDigest"]
            self.events.append("promote")
        elif operation == "update-service":
            self.count = args["desiredCount"]
            self.events.append(self.count)
        elif operation == "run-task":
            self.assertEqual(self.count, 0)
            self.assertTrue(all(self.suspended.values()))
            self.assertEqual(args["networkConfiguration"], NETWORK)
            self.assertEqual(args["taskDefinition"], "migration:1")
            command, = args["overrides"]["containerOverrides"][0]["command"]
            self.events.append(command)
            return {"tasks": [{"taskArn": command}]}
        else:
            self.fail(f"Unexpected request {service} {operation}")
        return {}

    def test_success_and_repeat_guard(self):
        self.job.preflight()
        self.job.migrate(NEW)
        self.assertEqual(self.events, [0, "--migrate-portfolios", "--verify-portfolios", "promote", 2])
        self.assertEqual(self.suspended, SCALING)
        with self.assertRaisesRegex(RuntimeError, "already initialized"):
            self.job.preflight()
        with self.assertRaisesRegex(RuntimeError, "already initialized"):
            self.job.migrate(NEW)

    def test_import_failure_restores_previous_api(self):
        self.failure = "--migrate-portfolios"
        with self.assertRaisesRegex(RuntimeError, "exit 1"):
            self.job.migrate(NEW)
        self.assertEqual(self.events, [0, "--migrate-portfolios", 2])
        self.assertEqual(self.digest, OLD)
        self.assertEqual(self.suspended, SCALING)

    def test_preflight_rejects_wrong_image_before_downtime(self):
        with patch.object(self.job, "latest", return_value=NEW):
            with self.assertRaisesRegex(RuntimeError, "differs"):
                self.job.preflight()
        self.assertEqual(self.events, [])

    def test_verification_failure_does_not_enable_writers(self):
        self.failure = "--verify-portfolios"
        with self.assertRaisesRegex(RuntimeError, "exit 1"):
            self.job.migrate(NEW)
        self.assertEqual(self.events, [0, "--migrate-portfolios", "--verify-portfolios"])
        self.assertEqual(self.digest, OLD)
        self.assertTrue(all(self.suspended.values()))

    def test_unknown_task_state_does_not_restart_writers(self):
        self.failure = "unknown"
        with self.assertRaises(migration.AwsError):
            self.job.migrate(NEW)
        self.assertEqual(self.events, [0, "--migrate-portfolios"])
        self.assertTrue(all(self.suspended.values()))


if __name__ == "__main__":
    unittest.main()
