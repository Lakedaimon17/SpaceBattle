#requires -Version 7.0
using namespace Microsoft.CodeAnalysis.CSharp.Syntax
param([string] $SourceRoot = (Join-Path $PSScriptRoot '../SpaceBattle.Lib'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName Microsoft.CodeAnalysis.CSharp
$root = (Resolve-Path -LiteralPath $SourceRoot).Path

function Test-RegistrationCall([InvocationExpressionSyntax] $Call) {
    $member = $Call.Expression
    $arguments = $Call.ArgumentList.Arguments
    return $member -is [MemberAccessExpressionSyntax] -and
        $member.Name.Identifier.ValueText -ceq 'Resolve' -and
        $member.Expression.GetLastToken().ValueText -ieq 'Ioc' -and
        $arguments.Count -ge 3 -and
        $arguments[0].Expression -is [LiteralExpressionSyntax] -and
        $arguments[0].Expression.Token.ValueText -ceq 'IoC.Register'
}

function Test-InRegistrationFactory($Creation) {
    foreach ($node in $Creation.Ancestors()) {
        if ($node -isnot [LambdaExpressionSyntax]) { continue }
        $argument = $node.Ancestors() | Where-Object { $_ -is [ArgumentSyntax] } | Select-Object -First 1
        if ($null -eq $argument) { continue }
        $call = $argument.Parent.Parent
        if ($call -is [InvocationExpressionSyntax] -and (Test-RegistrationCall $call) -and
            $call.ArgumentList.Arguments[2].Span.Equals($argument.Span)) {
            return $true
        }
    }
    return $false
}

foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse -Filter '*.cs') {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName)
    if ($relative -match '(^|[/\\])(bin|obj)([/\\]|$)') { continue }
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName))
    foreach ($node in $tree.GetRoot().DescendantNodes()) {
        if ($node -is [InvocationExpressionSyntax] -and $node.Parent -is [ExpressionStatementSyntax] -and
            (Test-RegistrationCall $node)) {
            $level = 'Error'
            $message = 'Команда регистрации отброшена. Проверьте вызов Execute().'
        }
        elseif ($node -is [ObjectCreationExpressionSyntax] -and
            $node.Type.ToString() -cmatch '(Command|Adapter|Strategy)(<.*>)?$' -and
            !(Test-InRegistrationFactory $node)) {
            $level = 'Review'
            $message = "Конструктор $($node.Type) вне лямбды регистрации. Проверьте владельца зависимости."
        }
        else { continue }

        [pscustomobject]@{
            Level = $level
            File = $relative.Replace('\', '/')
            Line = $node.GetLocation().GetLineSpan().StartLinePosition.Line + 1
            Message = $message
        }
    }
}
