using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Usage:
//   InspectGameApi <dll> <keyword...>              list types/fields/methods
//   InspectGameApi <dll> --il <Type> <Method>      dump method IL
class Program
{
    static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var t in types)
        {
            yield return t;
            foreach (var n in AllTypes(t.NestedTypes)) yield return n;
        }
    }

    static void Main(string[] args)
    {
        if (args.Length < 2) { Console.WriteLine("usage: InspectGameApi <dll> <keyword...> | <dll> --il <Type> <Method>"); return; }
        var module = ModuleDefinition.ReadModule(args[0]);

        if (args.Length >= 4 && args[1] == "--il")
        {
            var t = AllTypes(module.Types).FirstOrDefault(x => x.Name == args[2] || x.FullName == args[2]);
            if (t == null) { Console.WriteLine("type not found: " + args[2]); return; }
            foreach (var m in t.Methods.Where(x => x.Name == args[3]))
            {
                Console.WriteLine($"\n=== {t.FullName}.{m.Name} ===");
                if (!m.HasBody) { Console.WriteLine("  (no body)"); continue; }
                foreach (var i in m.Body.Instructions)
                    Console.WriteLine($"  {i.Offset:X4}: {i.OpCode.Name,-14} {i.Operand}");
            }
            return;
        }

        if (args.Length >= 3 && args[1] == "--ldstr")
        {
            string needle = args[2];
            foreach (var t in AllTypes(module.Types))
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var i in m.Body.Instructions)
                    {
                        if (i.OpCode == OpCodes.Ldstr && i.Operand is string s
                            && s.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                            Console.WriteLine($"{t.FullName}.{m.Name} @ IL_{i.Offset:X4}: ldstr \"{s}\"");
                    }
                }
            return;
        }

        if (args.Length >= 3 && args[1] == "--fieldwrite")
        {
            string field = args[2];
            foreach (var t in AllTypes(module.Types))
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var i in m.Body.Instructions)
                    {
                        if ((i.OpCode == OpCodes.Stfld || i.OpCode == OpCodes.Stsfld)
                            && i.Operand is FieldReference fr && fr.Name == field)
                            Console.WriteLine($"{t.FullName}.{m.Name} @ IL_{i.Offset:X4}: {i}");
                    }
                }
            return;
        }

        if (args.Length >= 3 && args[1] == "--call")
        {
            string target = args[2];
            foreach (var t in AllTypes(module.Types))
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    foreach (var i in m.Body.Instructions)
                    {
                        if (i.Operand is MethodReference mr && mr.Name == target)
                            Console.WriteLine($"{t.FullName}.{m.Name} @ IL_{i.Offset:X4}: {i.Operand}");
                    }
                }
            return;
        }

        if (args.Length >= 3 && args[1] == "--enum")
        {
            var t = module.Types.FirstOrDefault(x => x.Name == args[2] || x.FullName == args[2]);
            if (t == null) { Console.WriteLine("type not found: " + args[2]); return; }
            Console.WriteLine($"=== enum {t.FullName} ===");
            foreach (var f in t.Fields)
            {
                object val = f.HasConstant ? f.Constant : null;
                Console.WriteLine($"  {val,-8} {f.Name}");
            }
            return;
        }

        var keywords = args.Skip(1).Select(k => k.ToLower()).ToArray();

        foreach (var type in module.Types)
        {
            if (!keywords.Any(k => type.Name.ToLower().Contains(k) || type.FullName.ToLower().Contains(k)))
                continue;
            Console.WriteLine($"\n===== {type.FullName} (base={type.BaseType?.Name}) =====");
            foreach (var f in type.Fields)
                Console.WriteLine($"  FIELD {(f.IsPublic ? "public" : f.IsPrivate ? "private" : "internal"),-8} {f.FieldType.Name} {f.Name}");
            foreach (var p in type.Properties)
                Console.WriteLine($"  PROP  {p.PropertyType.Name} {p.Name} get={p.GetMethod?.Name} set={p.SetMethod?.Name}");
            foreach (var m in type.Methods.Where(m => !m.IsGetter && !m.IsSetter && !m.IsConstructor))
                Console.WriteLine($"  METHOD {(m.IsPublic ? "public" : m.IsPrivate ? "private" : "internal"),-8} {m.ReturnType.Name} {m.Name}({string.Join(", ", m.Parameters.Select(p => p.ParameterType.Name + " " + p.Name))})");
        }
    }
}
