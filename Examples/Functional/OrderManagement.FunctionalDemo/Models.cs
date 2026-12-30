// <copyright file="Models.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace OrderManagement.FunctionalDemo;

public sealed record OrderRow
{
    public int Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public decimal Total { get; set; }
    public string Status { get; set; } = "Draft";
}

public sealed record ContactRow
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SafeEmail { get; set; } = string.Empty;
}
