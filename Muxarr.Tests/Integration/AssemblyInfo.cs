using Microsoft.VisualStudio.TestTools.UnitTesting;

// A conversion stops only its own tools, so classes can run side by side.
[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.ClassLevel)]
