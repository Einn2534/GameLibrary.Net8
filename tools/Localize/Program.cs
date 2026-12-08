using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

string source=Path.GetFullPath(args[0]),report=Path.GetFullPath(args[1]);bool apply=args.Contains("--apply");
var rewriter=new LocalizationRewriter();
foreach(string path in Directory.EnumerateFiles(source,"*.cs").Where(p=>!new[]{"DraftVerification.cs","UiText.cs","LocalizationVerification.cs","DiagnosticConverter.cs"}.Contains(Path.GetFileName(p))).Order())
{
 var original=File.ReadAllText(path);var syntax=CSharpSyntaxTree.ParseText(original).GetRoot();var changed=rewriter.Visit(syntax)!;
 if(apply)File.WriteAllText(path,changed.ToFullString());
}
Directory.CreateDirectory(Path.GetDirectoryName(report)!);File.WriteAllText(report,JsonSerializer.Serialize(rewriter.Keys.Order().Select(key=>new{key,english=""}),new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));Console.WriteLine($"{rewriter.Keys.Count} distinct UI strings; {(apply?"applied":"scan only")}.");

sealed class LocalizationRewriter:CSharpSyntaxRewriter
{
 public HashSet<string> Keys=new();
 static bool Japanese(string text)=>text.Any(c=>c is >= '\u3040' and <= '\u30ff' or >= '\u3400' and <= '\u9fff');
 static bool Wrapped(SyntaxNode node)=>node.Parent is ArgumentSyntax arg&&arg.Parent?.Parent is InvocationExpressionSyntax call&&call.Expression.ToString().StartsWith("UiText.");
 public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)=>node.Identifier.ValueText is "BenchmarkUi" or "VerifyDrafts"?node:base.VisitMethodDeclaration(node);
 public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
 {
  var changed=(MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node)!;
  bool message=node.Name.Identifier.ValueText=="Message";
  bool diagnostic=node.Name.Identifier.ValueText is "Error" or "Reason" or "InspectionError" or "ProbeError";
  if(Wrapped(node)||(!message&&(!diagnostic||node.Parent is not InterpolationSyntax)))return changed;
  return SyntaxFactory.ParseExpression("UiText.Diagnostic("+changed.WithoutTrivia()+")").WithTriviaFrom(node);
 }
 public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
 {
  if(!node.IsKind(SyntaxKind.StringLiteralExpression)||!Japanese(node.Token.ValueText)||Wrapped(node))return base.VisitLiteralExpression(node);
  Keys.Add(node.Token.ValueText);return SyntaxFactory.ParseExpression("UiText.T("+node.WithoutTrivia()+")").WithTriviaFrom(node);
 }
 public override SyntaxNode? VisitInterpolatedStringExpression(InterpolatedStringExpressionSyntax node)
 {
  var changed=(InterpolatedStringExpressionSyntax)base.VisitInterpolatedStringExpression(node)!;
  if(Wrapped(node)||!node.Contents.OfType<InterpolatedStringTextSyntax>().Any(t=>Japanese(t.TextToken.ValueText)))return changed;
  int index=0;string format=string.Concat(node.Contents.Select(part=>part is InterpolatedStringTextSyntax text?text.TextToken.ValueText:part is InterpolationSyntax hole?"{"+(index++)+hole.AlignmentClause?.ToString()+hole.FormatClause?.ToString()+"}":""));
  Keys.Add(format);return SyntaxFactory.ParseExpression("UiText.F("+changed.WithoutTrivia()+")").WithTriviaFrom(node);
 }
}
