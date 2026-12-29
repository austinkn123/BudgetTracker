# Reads `aws cloudformation describe-change-set` output and lists the changes that github-deploy-role.yaml has no
# permission to make, one per line. Prints nothing when GitHub can run the update.

# Resource type -> the changes the role can make to it.
{
  "AWS::Lambda::Function": ["Modify"],
  "AWS::Logs::LogGroup": ["Modify"],
  "AWS::CloudWatch::Alarm": ["Add", "Modify", "Remove"],
  "AWS::Logs::MetricFilter": ["Add", "Modify", "Remove"],
  "AWS::Logs::QueryDefinition": ["Add", "Modify", "Remove"]
} as $allowed

| .Changes[].ResourceChange

# CloudFormation also lists resources that only point at a changed one, such as the schedule that calls a function. It
# leaves them alone when the value they point at, like the function's ARN, comes out the same.
| select(
    .Action != "Modify"
    or .Replacement == "True"
    or ((.Details // []) | length == 0 or any(.[]; .ChangeSource != "ResourceAttribute" and .ChangeSource != "ResourceReference"))
  )

| select((.Replacement == "True") or ((.Action as $action | $allowed[.ResourceType] // [] | index($action)) == null))
| "\(.Action) \(.ResourceType) \(.LogicalResourceId)\(if .Replacement == "True" then " (replaced)" else "" end)"
