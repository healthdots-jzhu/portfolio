resource "aws_dynamodb_table" "portfolio_data" {
  name         = "${var.project_name}-portfolio-${var.environment}-data"
  billing_mode = "PAY_PER_REQUEST"
  hash_key     = "PK"
  range_key    = "SK"

  attribute {
    name = "PK"
    type = "S"
  }

  attribute {
    name = "SK"
    type = "S"
  }

  point_in_time_recovery {
    enabled = true
  }

  lifecycle {
    prevent_destroy = true
  }
}

output "portfolio_data_table" {
  value = aws_dynamodb_table.portfolio_data.name
}
