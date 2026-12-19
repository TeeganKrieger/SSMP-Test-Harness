using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Text.RegularExpressions;
var m = ModuleDefinition.ReadModule(args[0]);
if (args.Length>1 && args[1]=="strings") {
  var rx = new Regex(args[2]);
  var set = new SortedSet<string>();
  foreach (var t in m.Types.SelectMany(Nested)) {
    foreach (var f in t.Fields) if (f.HasConstant && f.Constant is string cs && rx.IsMatch(cs)) set.Add(cs);
    foreach (var me in t.Methods) { if (!me.HasBody) continue; foreach (var i in me.Body.Instructions) if (i.OpCode==OpCodes.Ldstr && i.Operand is string s && rx.IsMatch(s)) set.Add(s); }
  }
  foreach (var s in set) Console.WriteLine(s);
  return;
}
var pat = args[1];
foreach (var t in m.Types.SelectMany(Nested)) {
  if (!Regex.IsMatch(t.FullName, pat, RegexOptions.IgnoreCase)) continue;
  Console.WriteLine($"TYPE {t.FullName} : {t.BaseType?.Name}");
  foreach (var f in t.Fields) Console.WriteLine($"   F {f.FieldType.Name} {f.Name}");
  foreach (var me in t.Methods) Console.WriteLine($"   M {me.ReturnType.Name} {me.Name}({string.Join(",", me.Parameters.Select(p=>p.ParameterType.Name))})");
}
static IEnumerable<TypeDefinition> Nested(TypeDefinition t){ yield return t; foreach(var n in t.NestedTypes.SelectMany(Nested)) yield return n; }
